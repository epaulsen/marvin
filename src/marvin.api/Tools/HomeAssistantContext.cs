using System.Globalization;
using System.Reactive.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marvin.Api.Configuration;
using Microsoft.Extensions.Options;
using NetDaemon.Client;
using NetDaemon.Client.HomeAssistant.Extensions;
using NetDaemon.Client.HomeAssistant.Model;

namespace Marvin.Api.Tools;

internal interface IHomeAssistantContext
{
    string? GetSnapshot();
}

internal sealed class HomeAssistantContext(
    IOptions<MarvinOptions> options,
    IHomeAssistantClient client,
    IAgentToolProvider toolProvider,
    TimeProvider clock,
    ILogger<HomeAssistantContext> logger) : BackgroundService, IHomeAssistantContext
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    private readonly HomeAssistantContextCache cache = new(clock);

    public string? GetSnapshot() => cache.GetSnapshot();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var configuration = options.Value;
        if (!configuration.HomeAssistantMcpEnabled)
            return;

        if (!Uri.TryCreate(configuration.HomeAssistantUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || string.IsNullOrWhiteSpace(configuration.HomeAssistantToken))
        {
            logger.LogWarning("Home Assistant context is disabled: URL or token is invalid");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await client.ConnectAsync(uri.Host, uri.Port,
                    uri.Scheme == Uri.UriSchemeHttps, configuration.HomeAssistantToken, stoppingToken);
                await RunConnectionAsync(connection, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                logger.LogWarning("Home Assistant context unavailable; retrying");
            }
            finally
            {
                cache.Clear();
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task RunConnectionAsync(IHomeAssistantConnection connection, CancellationToken cancellationToken)
    {
        var sync = new object();
        var buffered = new Dictionary<string, HassState?>(StringComparer.Ordinal);
        var initialized = false;
        var exposed = await ReadExposureAsync(connection, cancellationToken);
        cache.SetExposure(exposed);
        var events = await connection.SubscribeToHomeAssistantEventsAsync("state_changed", cancellationToken);
        using var subscription = events.Subscribe(evt =>
        {
            try
            {
                if (evt.DataElement is null)
                    return;
                var change = evt.ToStateChangedEvent();
                if (change is null || !HomeAssistantContextCache.IsTrackedDomain(change.EntityId))
                    return;
                lock (sync)
                {
                    if (!cache.IsExposed(change.EntityId))
                        return;
                    if (!initialized)
                        buffered[change.EntityId] = change.NewState;
                    else
                        cache.UpdateState(change.EntityId, change.NewState);
                }
            }
            catch (JsonException)
            {
                logger.LogWarning("Ignoring invalid Home Assistant state event");
            }
        });

        async Task LoadStatesAsync()
        {
            var states = await connection.GetStatesAsync(cancellationToken)
                ?? throw new InvalidDataException("Home Assistant returned no states.");
            lock (sync)
            {
                cache.ReplaceStates(states);
                foreach (var (id, state) in buffered)
                    cache.UpdateState(id, state);
                buffered.Clear();
                initialized = true;
            }
        }

        await LoadStatesAsync();
        var disconnected = connection.WaitForConnectionToCloseAsync(cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            await RefreshCatalogAsync(connection, exposed, cancellationToken);
            var delay = Task.Delay(RefreshInterval, clock, cancellationToken);
            if (await Task.WhenAny(delay, disconnected) == disconnected)
                return;
            await delay;

            exposed = await ReadExposureAsync(connection, cancellationToken);
            bool added;
            lock (sync)
            {
                added = cache.SetExposure(exposed);
                if (added)
                    initialized = false;
            }
            if (added)
                await LoadStatesAsync();
        }
    }

    private async Task<HashSet<string>> ReadExposureAsync(
        IHomeAssistantConnection connection, CancellationToken cancellationToken)
    {
        await using var session = await toolProvider.OpenAsync(cancellationToken);
        if (session is null || !await session.RefreshAssistExposureAsync(cancellationToken))
            throw new InvalidOperationException("Home Assistant Assist exposure is unavailable.");
        return HomeAssistantContextCache.ParseExposed(
            await SendAsync(connection, "homeassistant/expose_entity/list", cancellationToken));
    }

    private async Task RefreshCatalogAsync(
        IHomeAssistantConnection connection, HashSet<string> exposed, CancellationToken cancellationToken)
    {
        var areasTask = SendAsync(connection, "config/area_registry/list", cancellationToken);
        var entitiesTask = SendAsync(connection, "config/entity_registry/list", cancellationToken);
        var devicesTask = SendAsync(connection, "config/device_registry/list", cancellationToken);
        await Task.WhenAll(areasTask, entitiesTask, devicesTask);

        var entities = await entitiesTask;
        var relevantIds = entities.EnumerateArray()
            .Select(entity => HomeAssistantContextCache.StringProperty(entity, "entity_id"))
            .Where(id => id is not null && exposed.Contains(id) && HomeAssistantContextCache.IsTrackedDomain(id))
            .Cast<string>()
            .ToArray();

        JsonElement? extended = null;
        if (relevantIds.Length > 0)
        {
            extended = await connection.SendCommandAndReturnResponseRawAsync(
                new EntityEntriesCommand { Type = "config/entity_registry/get_entries", EntityIds = relevantIds },
                cancellationToken) ?? throw new InvalidDataException("Home Assistant returned no entity details.");
        }

        cache.SetCatalog(await areasTask, entities, await devicesTask, exposed, extended);
        logger.LogDebug("Home Assistant context catalog updated");
    }

    private static async Task<JsonElement> SendAsync(
        IHomeAssistantConnection connection, string type, CancellationToken cancellationToken) =>
        await connection.SendCommandAndReturnResponseRawAsync(new CommandMessage { Type = type }, cancellationToken)
        ?? throw new InvalidDataException("Home Assistant returned an empty catalog response.");

    private sealed record EntityEntriesCommand : CommandMessage
    {
        [JsonPropertyName("entity_ids")]
        public required string[] EntityIds { get; init; }
    }
}

internal sealed class HomeAssistantContextCache(TimeProvider clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly object sync = new();
    private Dictionary<string, HassState> states = new(StringComparer.Ordinal);
    private HashSet<string> exposed = new(StringComparer.Ordinal);
    private List<Area>? areas;
    private List<Entity> entities = [];
    private DateTimeOffset expires;

    internal static bool IsTrackedDomain(string id) =>
        id.StartsWith("light.", StringComparison.Ordinal)
        || id.StartsWith("climate.", StringComparison.Ordinal)
        || id.StartsWith("sensor.", StringComparison.Ordinal);

    internal void Clear()
    {
        lock (sync)
        {
            areas = null;
            entities = [];
            states.Clear();
            exposed.Clear();
        }
    }

    internal bool SetExposure(HashSet<string> entityIds)
    {
        var next = entityIds.Where(IsTrackedDomain).ToHashSet(StringComparer.Ordinal);
        lock (sync)
        {
            if (exposed.SetEquals(next))
                return false;
            var added = next.Except(exposed).Any();
            exposed = next;
            foreach (var id in states.Keys.Where(id => !exposed.Contains(id)).ToArray())
                states.Remove(id);
            areas = null;
            entities = [];
            return added;
        }
    }

    internal bool IsExposed(string id)
    {
        lock (sync)
            return exposed.Contains(id);
    }

    internal void ReplaceStates(IEnumerable<HassState> values)
    {
        lock (sync)
            states = values.Where(state => exposed.Contains(state.EntityId))
                .ToDictionary(state => state.EntityId, StringComparer.Ordinal);
    }

    internal void UpdateState(string id, HassState? state)
    {
        lock (sync)
        {
            if (!exposed.Contains(id))
                return;
            if (state is null)
                states.Remove(id);
            else
                states[id] = state;
        }
    }

    internal void SetCatalog(JsonElement areaData, JsonElement entityData, JsonElement deviceData,
        HashSet<string> exposed, JsonElement? extended)
    {
        HashSet<string> activeIds;
        lock (sync)
            activeIds = states.Keys.ToHashSet(StringComparer.Ordinal);
        var devices = deviceData.EnumerateArray()
            .Where(device => StringProperty(device, "id") is not null)
            .ToDictionary(device => StringProperty(device, "id")!, device => device.Clone(), StringComparer.Ordinal);
        var newAreas = areaData.EnumerateArray().Select(area => new Area(
            StringProperty(area, "area_id") ?? throw new InvalidDataException("Area ID missing."),
            StringProperty(area, "name") ?? throw new InvalidDataException("Area name missing."),
            StringArray(area, "aliases"),
            ExposedSensor(area, "temperature_entity_id", exposed),
            ExposedSensor(area, "humidity_entity_id", exposed))).ToList();
        var newEntities = new List<Entity>();
        foreach (var entity in entityData.EnumerateArray())
        {
            var id = StringProperty(entity, "entity_id");
            if (id is null || !exposed.Contains(id) || !activeIds.Contains(id)
                || !(id.StartsWith("light.", StringComparison.Ordinal) || id.StartsWith("climate.", StringComparison.Ordinal)))
                continue;

            var areaId = StringProperty(entity, "area_id");
            var deviceId = StringProperty(entity, "device_id");
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (areaId is null && deviceId is not null && visited.Add(deviceId)
                && devices.TryGetValue(deviceId, out var device))
            {
                areaId = StringProperty(device, "area_id");
                deviceId = StringProperty(device, "parent_device_id");
            }
            JsonElement details = default;
            if (extended is { ValueKind: JsonValueKind.Object } && extended.Value.TryGetProperty(id, out var entry))
                details = entry;
            newEntities.Add(new Entity(id, areaId, StringProperty(entity, "name") ?? StringProperty(entity, "original_name"),
                StringArray(details, "aliases")));
        }
        var registeredIds = newEntities.Select(entity => entity.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in exposed)
            if (activeIds.Contains(id) && !registeredIds.Contains(id)
                && (id.StartsWith("light.", StringComparison.Ordinal) || id.StartsWith("climate.", StringComparison.Ordinal)))
                newEntities.Add(new Entity(id, null, null, []));

        lock (sync)
        {
            areas = newAreas;
            entities = newEntities;
            expires = clock.GetUtcNow() + TimeSpan.FromMinutes(5);
        }
    }

    internal string? GetSnapshot()
    {
        lock (sync)
        {
            if (areas is null || clock.GetUtcNow() >= expires)
                return null;

            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var area in areas)
            {
                var matching = entities.Where(entity => entity.AreaId == area.Id).ToArray();
                result[area.Name] = AreaSnapshot(area, matching);
            }
            var knownAreas = areas.Select(area => area.Id).ToHashSet(StringComparer.Ordinal);
            var unassigned = entities.Where(entity => entity.AreaId is null || !knownAreas.Contains(entity.AreaId)).ToArray();
            return JsonSerializer.Serialize(new
            {
                areas = result,
                unassigned = unassigned.Length == 0 ? null : EntitySnapshots(unassigned)
            }, JsonOptions);
        }
    }

    private object AreaSnapshot(Area area, Entity[] matching) => new
    {
        aliases = area.Aliases.Length == 0 ? null : area.Aliases,
        temperature = SensorSnapshot(area.TemperatureId),
        humidity = SensorSnapshot(area.HumidityId),
        lights = EntitySnapshots(matching.Where(entity => entity.Id.StartsWith("light.", StringComparison.Ordinal)).ToArray()),
        climate = EntitySnapshots(matching.Where(entity => entity.Id.StartsWith("climate.", StringComparison.Ordinal)).ToArray())
    };

    private object[]? EntitySnapshots(Entity[] entries) => entries.Length == 0 ? null : entries.Select(entity =>
    {
        states.TryGetValue(entity.Id, out var state);
        var attrs = state?.AttributesJson;
        var brightness = NumberProperty(attrs, "brightness");
        return (object)new
        {
            entity_id = entity.Id,
            name = StringProperty(attrs, "friendly_name") ?? entity.Name ?? entity.Id,
            aliases = entity.Aliases.Length == 0 ? null : entity.Aliases,
            state = state?.State,
            brightness_pct = BrightnessPercent(brightness),
            current_temperature = NumberProperty(attrs, "current_temperature"),
            target_temperature = NumberProperty(attrs, "temperature"),
            temperature_unit = StringProperty(attrs, "temperature_unit")
        };
    }).ToArray();

    private object? SensorSnapshot(string? id)
    {
        if (id is null)
            return null;
        states.TryGetValue(id, out var state);
        var value = double.TryParse(state?.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) ? (double?)number : null;
        return new
        {
            entity_id = id,
            value,
            unit = StringProperty(state?.AttributesJson, "unit_of_measurement"),
            state = value is null ? state?.State ?? "unknown" : null
        };
    }

    internal static HashSet<string> ParseExposed(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("exposed_entities", out var all)
            || all.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Home Assistant exposure data is invalid.");
        return all.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty("conversation", out var assist)
                && assist.ValueKind == JsonValueKind.True)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string? ExposedSensor(JsonElement area, string key, HashSet<string> exposed)
    {
        var id = StringProperty(area, key);
        return id is not null && exposed.Contains(id) ? id : null;
    }

    internal static string? StringProperty(JsonElement? element, string key) =>
        element is { ValueKind: JsonValueKind.Object } && element.Value.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? NumberProperty(JsonElement? element, string key) =>
        element is { ValueKind: JsonValueKind.Object } && element.Value.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : null;

    private static int? BrightnessPercent(double? brightness)
    {
        if (brightness is null)
            return null;
        var percent = Math.Clamp((int)Math.Round(brightness.Value * 100 / 255), 0, 100);
        return brightness > 0 ? Math.Max(1, percent) : percent;
    }

    private static string[] StringArray(JsonElement? element, string key) =>
        element is { ValueKind: JsonValueKind.Object } && element.Value.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];

    private sealed record Area(string Id, string Name, string[] Aliases, string? TemperatureId, string? HumidityId);
    private sealed record Entity(string Id, string? AreaId, string? Name, string[] Aliases);
}
