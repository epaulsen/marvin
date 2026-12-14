using System.Text.Json;
using System.Reactive.Subjects;
using Marvin.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.Client;
using NetDaemon.Client.HomeAssistant.Model;
using NetDaemon.Client.Internal.HomeAssistant.Commands;
using OpenAI.Chat;
using Xunit;

namespace Marvin.Api.Tests;

public sealed class HomeAssistantContextTests
{
    [Fact]
    public void SnapshotIncludesOnlyExposedEntitiesAndSelectedSensors()
    {
        var clock = new TestClock();
        var cache = new HomeAssistantContextCache(clock);
        var exposed = HomeAssistantContextCache.ParseExposed(Json("""
            {"exposed_entities":{"light.table":{"conversation":true},"light.other":{"conversation":true},
            "light.unregistered":{"conversation":true},
            "light.private":{"cloud.alexa":true},"sensor.room_temperature":{"conversation":true},
            "sensor.private_humidity":{"conversation":false}}}
            """));
        cache.SetExposure(exposed);
        cache.ReplaceStates([
            State("light.table", "on", """{"friendly_name":"Bordlys","brightness":102}"""),
            State("light.other", "on", """{"friendly_name":"Bordlys","brightness":1}"""),
            State("light.unregistered", "off", """{"friendly_name":"Ekstralys"}"""),
            State("light.private", "on", """{"friendly_name":"Privat"}"""),
            State("sensor.room_temperature", "22.1", """{"unit_of_measurement":"°C"}"""),
            State("sensor.private_humidity", "45", """{"unit_of_measurement":"%"}""")
        ]);
        cache.SetCatalog(
            Json("""
                [{"area_id":"living","name":"Stue","aliases":["stua"],
                "temperature_entity_id":"sensor.room_temperature","humidity_entity_id":"sensor.private_humidity"}]
                """),
            Json("""
                [{"entity_id":"light.table","area_id":null,"device_id":"device"},
                {"entity_id":"light.other","area_id":"living"},
                {"entity_id":"light.private","area_id":"living"}]
                """),
            Json("""
                [{"id":"device","area_id":null,"parent_device_id":"parent"},
                {"id":"parent","area_id":"living"}]
                """),
            exposed,
            Json("""{"light.table":{"aliases":[null,"Spisebord"]},"light.other":{"aliases":[]}}"""));

        using var snapshot = JsonDocument.Parse(cache.GetSnapshot()!);
        var area = snapshot.RootElement.GetProperty("areas").GetProperty("Stue");
        Assert.Equal("stua", area.GetProperty("aliases")[0].GetString());
        Assert.Equal(22.1, area.GetProperty("temperature").GetProperty("value").GetDouble());
        Assert.False(area.TryGetProperty("humidity", out _));
        var lights = area.GetProperty("lights");
        Assert.Equal(2, lights.GetArrayLength());
        Assert.Equal("light.table", lights[0].GetProperty("entity_id").GetString());
        Assert.Equal("Bordlys", lights[0].GetProperty("name").GetString());
        Assert.Equal("Spisebord", lights[0].GetProperty("aliases")[0].GetString());
        Assert.Equal(40, lights[0].GetProperty("brightness_pct").GetInt32());
        Assert.Equal("on", lights[1].GetProperty("state").GetString());
        Assert.Equal(1, lights[1].GetProperty("brightness_pct").GetInt32());
        Assert.Equal("light.unregistered", snapshot.RootElement.GetProperty("unassigned")[0]
            .GetProperty("entity_id").GetString());
        Assert.DoesNotContain("private", snapshot.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void StateUpdatesAreReflectedAndStaleOrClearedCatalogIsNotSent()
    {
        var clock = new TestClock();
        var cache = new HomeAssistantContextCache(clock);
        cache.SetExposure(new HashSet<string>(["sensor.room"], StringComparer.Ordinal));
        cache.ReplaceStates([State("sensor.room", "20", """{"unit_of_measurement":"°C"}""")]);
        cache.SetCatalog(Json("""[{"area_id":"room","name":"Rom","temperature_entity_id":"sensor.room"}]"""),
            Json("[]"), Json("[]"), new HashSet<string>(["sensor.room"], StringComparer.Ordinal), null);

        cache.UpdateState("sensor.room", State("sensor.room", "21.5", """{"unit_of_measurement":"°C"}"""));
        using (var snapshot = JsonDocument.Parse(cache.GetSnapshot()!))
            Assert.Equal(21.5, snapshot.RootElement.GetProperty("areas").GetProperty("Rom")
                .GetProperty("temperature").GetProperty("value").GetDouble());

        cache.UpdateState("sensor.room", null);
        using (var snapshot = JsonDocument.Parse(cache.GetSnapshot()!))
            Assert.Equal("unknown", snapshot.RootElement.GetProperty("areas").GetProperty("Rom")
                .GetProperty("temperature").GetProperty("state").GetString());

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(cache.GetSnapshot());
        cache.Clear();
        Assert.Null(cache.GetSnapshot());
    }

    [Fact]
    public void InvalidExposureResponseIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => HomeAssistantContextCache.ParseExposed(Json("{}")));
    }

    [Fact]
    public void UnexposedStatesAreNotCachedAndRemovedStatesAreEvicted()
    {
        var cache = new HomeAssistantContextCache(new TestClock());
        var visible = new HashSet<string>(["sensor.visible"], StringComparer.Ordinal);
        var other = new HashSet<string>(["sensor.private"], StringComparer.Ordinal);
        cache.SetExposure(visible);
        cache.ReplaceStates([
            State("sensor.visible", "20", "{}"),
            State("sensor.private", "30", "{}")
        ]);
        cache.UpdateState("sensor.private", State("sensor.private", "31", "{}"));
        Assert.False(cache.IsExposed("sensor.private"));

        cache.SetExposure(other);
        Assert.False(cache.IsExposed("sensor.visible"));
        cache.SetCatalog(Json("""[{"area_id":"room","name":"Rom","temperature_entity_id":"sensor.private"}]"""),
            Json("[]"), Json("[]"), other, null);
        using (var snapshot = JsonDocument.Parse(cache.GetSnapshot()!))
            Assert.Equal("unknown", snapshot.RootElement.GetProperty("areas").GetProperty("Rom")
                .GetProperty("temperature").GetProperty("state").GetString());

        cache.SetExposure(visible);
        Assert.Null(cache.GetSnapshot());
        cache.SetCatalog(Json("""[{"area_id":"room","name":"Rom","temperature_entity_id":"sensor.visible"}]"""),
            Json("[]"), Json("[]"), visible, null);
        using var refreshed = JsonDocument.Parse(cache.GetSnapshot()!);
        Assert.Equal("unknown", refreshed.RootElement.GetProperty("areas").GetProperty("Rom")
            .GetProperty("temperature").GetProperty("state").GetString());
    }

    [Fact]
    public async Task BuffersChangesDuringInitialSnapshotAndDropsContextOnDisconnect()
    {
        var connection = new FakeConnection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:McpEnabled"] = "true",
            ["HomeAssistant:Url"] = "http://homeassistant.local:8123",
            ["HomeAssistant:Token"] = "test-token"
        }).Build();
        var service = new HomeAssistantContext(TestServices.Marvin(configuration), new FakeClient(connection), new FakeToolProvider(),
            TimeProvider.System, NullLogger<HomeAssistantContext>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await connection.StatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            connection.Events.OnNext(new HassEvent
            {
                EventType = "state_changed",
                DataElement = Json("""
                    {"entity_id":"light.lamp","new_state":{"entity_id":"light.lamp",
                    "state":"on","attributes":{"friendly_name":"Lampe","brightness":128}}}
                    """)
            });
            connection.States.TrySetResult([State("light.lamp", "off", """{"friendly_name":"Lampe"}""")]);
            await WaitUntilAsync(() => service.GetSnapshot() is not null);
            using (var snapshot = JsonDocument.Parse(service.GetSnapshot()!))
                Assert.Equal("on", snapshot.RootElement.GetProperty("areas").GetProperty("Rom")
                    .GetProperty("lights")[0].GetProperty("state").GetString());

            connection.Events.OnNext(new HassEvent
            {
                EventType = "state_changed",
                DataElement = Json("""
                    {"entity_id":"light.lamp","new_state":{"entity_id":"light.lamp",
                    "state":"off","attributes":{"friendly_name":"Lampe"}}}
                    """)
            });
            using (var snapshot = JsonDocument.Parse(service.GetSnapshot()!))
                Assert.Equal("off", snapshot.RootElement.GetProperty("areas").GetProperty("Rom")
                    .GetProperty("lights")[0].GetProperty("state").GetString());

            connection.Closed.TrySetResult();
            await WaitUntilAsync(() => service.GetSnapshot() is null);
        }
        finally
        {
            await service.StopAsync(TestContext.Current.CancellationToken);
            service.Dispose();
        }
    }

    [Fact]
    public async Task NewlyExposedSensorsAreLoadedWithoutLosingConcurrentChanges()
    {
        var connection = new FakeConnection();
        var clock = new ManualClock();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:McpEnabled"] = "true",
            ["HomeAssistant:Url"] = "http://homeassistant.local:8123",
            ["HomeAssistant:Token"] = "test-token"
        }).Build();
        var service = new HomeAssistantContext(TestServices.Marvin(configuration), new FakeClient(connection), new FakeToolProvider(),
            clock, NullLogger<HomeAssistantContext>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await connection.StatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            connection.States.TrySetResult([
                State("light.lamp", "off", "{}"),
                State("sensor.private", "30", """{"unit_of_measurement":"°C"}""")
            ]);
            await WaitUntilAsync(() => service.GetSnapshot() is not null);
            await clock.TimerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            using (var snapshot = JsonDocument.Parse(service.GetSnapshot()!))
                Assert.False(snapshot.RootElement.GetProperty("areas").GetProperty("Rom").TryGetProperty("temperature", out _));

            connection.IncludePrivate = true;
            clock.Advance();
            await connection.SecondStatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Null(service.GetSnapshot());
            connection.Events.OnNext(new HassEvent
            {
                EventType = "state_changed",
                DataElement = Json("""
                    {"entity_id":"sensor.private","new_state":{"entity_id":"sensor.private",
                    "state":"31","attributes":{"unit_of_measurement":"°C"}}}
                    """)
            });
            connection.SecondStates.TrySetResult([
                State("light.lamp", "off", "{}"),
                State("sensor.private", "30", """{"unit_of_measurement":"°C"}""")
            ]);
            await WaitUntilAsync(() => service.GetSnapshot() is not null);
            using var updated = JsonDocument.Parse(service.GetSnapshot()!);
            Assert.Equal(31, updated.RootElement.GetProperty("areas").GetProperty("Rom")
                .GetProperty("temperature").GetProperty("value").GetDouble());
        }
        finally
        {
            await service.StopAsync(TestContext.Current.CancellationToken);
            service.Dispose();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static HassState State(string id, string value, string attributes) =>
        new() { EntityId = id, State = value, AttributesJson = Json(attributes) };

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan value) => now += value;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private ManualTimer? timer;
        public TaskCompletionSource TimerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new ManualTimer(callback, state);
            TimerStarted.TrySetResult();
            return timer;
        }
        public void Advance()
        {
            now += TimeSpan.FromMinutes(5);
            timer!.Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Fire() => callback(state);
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeToolProvider : IAgentToolProvider
    {
        public Task<IAgentToolSession?> OpenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IAgentToolSession?>(new FakeToolSession());
    }

    private sealed class FakeToolSession : IAgentToolSession
    {
        public IReadOnlyList<ChatTool> Tools => [];
        public Task<AgentToolResult> CallAsync(string name, string arguments, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentToolResult("ok"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeClient(FakeConnection connection) : IHomeAssistantClient
    {
        private int connections;
        public Task<IHomeAssistantConnection> ConnectAsync(string host, int port, bool ssl, string token,
            CancellationToken cancelToken) => ConnectAsync(host, port, ssl, token, "", cancelToken);
        public async Task<IHomeAssistantConnection> ConnectAsync(string host, int port, bool ssl, string token,
            string websocketPath, CancellationToken cancelToken)
        {
            if (Interlocked.Increment(ref connections) == 1)
                return connection;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancelToken);
            throw new InvalidOperationException();
        }
    }

    private sealed class FakeConnection : IHomeAssistantConnection
    {
        public Subject<HassEvent> Events { get; } = new();
        public TaskCompletionSource StatesRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyCollection<HassState>> States { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStatesRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyCollection<HassState>> SecondStates { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool IncludePrivate;
        private int stateRequests;

        public Task<IObservable<HassEvent>> SubscribeToHomeAssistantEventsAsync(string? eventType, CancellationToken cancelToken) =>
            Task.FromResult<IObservable<HassEvent>>(Events);
        public Task WaitForConnectionToCloseAsync(CancellationToken cancelToken) => Closed.Task.WaitAsync(cancelToken);
        public async Task<TResult?> SendCommandAndReturnResponseAsync<T, TResult>(T command, CancellationToken cancelToken)
            where T : CommandMessage
        {
            Assert.Equal("get_states", command.Type);
            if (Interlocked.Increment(ref stateRequests) == 1)
            {
                StatesRequested.TrySetResult();
                return (TResult)(object)await States.Task.WaitAsync(cancelToken);
            }
            SecondStatesRequested.TrySetResult();
            return (TResult)(object)await SecondStates.Task.WaitAsync(cancelToken);
        }
        public Task<JsonElement?> SendCommandAndReturnResponseRawAsync<T>(T command, CancellationToken cancelToken)
            where T : CommandMessage => Task.FromResult<JsonElement?>(command.Type switch
            {
                "config/area_registry/list" => Json("""[{"area_id":"room","name":"Rom","temperature_entity_id":"sensor.private"}]"""),
                "config/entity_registry/list" => Json("""[{"entity_id":"light.lamp","area_id":"room"}]"""),
                "config/device_registry/list" => Json("[]"),
                "homeassistant/expose_entity/list" => Json(IncludePrivate
                    ? """{"exposed_entities":{"light.lamp":{"conversation":true},"sensor.private":{"conversation":true}}}"""
                    : """{"exposed_entities":{"light.lamp":{"conversation":true}}}"""),
                "config/entity_registry/get_entries" => Json("""{"light.lamp":{"aliases":[]}}"""),
                _ => throw new InvalidOperationException(command.Type)
            });
        public Task SendCommandAsync<T>(T command, CancellationToken cancelToken) where T : CommandMessage =>
            throw new NotSupportedException();
        public Task<HassMessage?> SendCommandAndReturnHassMessageResponseAsync<T>(T command, CancellationToken cancelToken)
            where T : CommandMessage => throw new NotSupportedException();
        public Task<T?> GetApiCallAsync<T>(string apiPath, CancellationToken cancelToken) => throw new NotSupportedException();
        public Task<T?> PostApiCallAsync<T>(string apiPath, CancellationToken cancelToken, object? data = null) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
