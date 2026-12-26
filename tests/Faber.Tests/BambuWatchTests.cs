using System.Globalization;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Diagnostics.PacketInspection;

namespace Faber.Tests;

public sealed class BambuWatchTests
{
    private const string DeviceId = "01P00A000000001";
    private const string AccessCode = "testcode";
    private const string AlertA = """{"attr":1,"code":7}""";
    private const string AlertB = """{"attr":2,"code":7}""";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_service_scope_ends_a_pending_watch(bool asynchronous)
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var services = new ServiceCollection();
        services.AddScoped<IPrinterWatchDriver>(_ => new BambuWatch(new Current(), broker.Port, [broker.Root]));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var watch = scope.ServiceProvider.GetRequiredService<IPrinterWatchDriver>();
        var initial = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Hms(), token);
        await initial;
        var pending = watch.NextAsync(token);
        if (asynchronous)
            await scope.DisposeAsync();
        else
            DisposeSynchronously(scope);
        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    [Fact]
    public async Task TaskIdOnlyDeltaProducesANewFrameForSameNameAndProgress()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root]);
        var first = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"RUNNING","task_id":"701","subtask_name":"parts","mc_percent":20}}""", token);
        var previous = Status(await first);
        await broker.ReportAsync("""{"print":{"msg":1,"task_id":"702"}}""", token);
        var next = Status(await watch.NextAsync(token));
        Assert.Equal("701", previous.DeviceTaskId);
        Assert.Equal(previous with { DeviceTaskId = "702" }, next);
    }

    private static void DisposeSynchronously(AsyncServiceScope scope) => scope.Dispose();

    [Fact]
    public async Task One_session_ignores_stale_and_unrelated_frames_and_tracks_HMS_identities()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        await broker.ReportAsync("""{"print":{"gcode_state":"FINISH"}}""", token, retain: true);
        var client = new MqttClientFactory().CreateMqttClient();
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root], mqttClient: client);
        var initial = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        Assert.Equal($"device/{DeviceId}/report", await broker.Subscription.Task.WaitAsync(token));
        await SendUnrelatedReportsAsync(broker, client, token);
        await broker.ReportAsync("""{"print":{"msg":1,"gcode_state":"RUNNING"}}""", token);
        var first = await initial;
        Assert.Equal(["status", "temperatures", "errors"], first.Sections.Select(s => s.Section), StringComparer.Ordinal);
        Assert.Equal("RUNNING", Status(first).State);
        Assert.Equal("unknown", Source(first).State);

        await broker.ReportAsync(Hms(AlertA, AlertB), token);
        var active = Source(await watch.NextAsync(token));
        Assert.Equal("active", active.State);
        Assert.Equal([1u, 2u], active.Active!.Select(item => item.Attr!.Value));

        await broker.ReportAsync(Hms(AlertB, AlertA), token);
        await broker.ReportAsync(Hms(AlertA, "{}"), token);
        var incomplete = Source(await watch.NextAsync(token));
        Assert.Equal("partial", incomplete.Coverage);
        Assert.Empty(incomplete.Cleared);

        await broker.ReportAsync(Hms(AlertA), token);
        var replaced = Source(await watch.NextAsync(token));
        var clearedB = Assert.Single(replaced.Cleared);
        Assert.Equal(2u, clearedB.Attr);
        Assert.Equal(replaced.ObservedAt, clearedB.ClearedObservedAt);
        await broker.ReportAsync(Hms(), token);
        var clear = Source(await watch.NextAsync(token));
        Assert.Equal("clear", clear.State);
        Assert.Equal(2, clear.Cleared.Length);
        Assert.Contains(clearedB, clear.Cleared);

        await broker.ReportAsync(Hms(AlertA), token);
        var again = Source(await watch.NextAsync(token));
        Assert.Equal(1u, Assert.Single(again.Active!).Attr);
        Assert.Equal(clearedB, Assert.Single(again.Cleared));
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(1, broker.RequestCount);
    }

    [Fact]
    public async Task HMS_can_start_the_watch_and_other_updates_preserve_its_time()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root]);
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var initial = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Hms(AlertA), token);
        var first = await initial;
        Assert.Null(Status(first).State);
        var alarm = Source(first);
        Assert.Equal("active", alarm.State);
        Assert.Equal(DateTimeOffset.Parse(first.ObservedAt, CultureInfo.InvariantCulture), alarm.ObservedAt);

        await broker.ReportAsync("""{"print":{"print_error":7,"mc_print_error_code":0}}""", token);
        var codes = await watch.NextAsync(token);
        Assert.Equal(alarm.ObservedAt, Source(codes).ObservedAt);
        Assert.Equal("active", Source(codes, "print_error").State);
        Assert.Equal("clear", Source(codes, "mc_print_error_code").State);
        await broker.ReportAsync("""{"print":{"print_error":7,"mc_print_error_code":0}}""", token);
        await broker.ReportAsync("""{"print":{"print_error":0,"mc_print_error_code":7}}""", token);
        var swapped = await watch.NextAsync(token);
        Assert.Equal("clear", Source(swapped, "print_error").State);
        Assert.Equal("active", Source(swapped, "mc_print_error_code").State);
        await broker.ReportAsync("""{"print":{"hms":null}}""", token);
        var unknown = Source(await watch.NextAsync(token));
        Assert.Equal("unknown", unknown.State);
        Assert.Empty(unknown.Cleared);
    }

    [Fact]
    public async Task Temperature_only_reports_start_the_watch_and_each_zone_can_change_independently()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root]);
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var initial = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync("""{"print":{"chamber_temper":30}}""", token);
        Assert.Equal(30, Reading(await initial, "chamber").Celsius);
        await broker.ReportAsync(BambuComponentsTests.DualAms, token);
        var tools = await watch.NextAsync(token);
        Assert.Equal(220, Reading(tools, "nozzle-0").Celsius);
        Assert.Equal(159, Reading(tools, "nozzle-1").Celsius);
        await broker.ReportAsync("""{"print":{"device":{"extruder":{"info":[{"id":1,"temp":5898400}]}}}}""", token);
        var changed = await watch.NextAsync(token);
        Assert.Equal(Status(tools), Status(changed));
        Assert.Equal(new BambuTemperature(160, 90), Reading(changed, "nozzle-1"));
        await broker.ReportAsync("""{"print":{"device":{"bed_temp":655380}}}""", token);
        Assert.Equal(new BambuTemperature(20, 10), Reading(await watch.NextAsync(token), "bed"));
    }

    [Fact]
    public async Task Initial_timeout_ignores_irrelevant_reports()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;

        // NextAsync starts its three-second deadline before CONNECT. Prepare the loopback
        // session under the test limit so a slow handshake cannot consume that deadline.
        using var client = new MqttClientFactory().CreateMqttClient();
        var options = BambuLanReader.CreateOptions("127.0.0.1", DeviceId, AccessCode, broker.Port, [broker.Root]);
        var connection = await client.ConnectAsync(options, token);
        var subscription = await client.SubscribeAsync($"device/{DeviceId}/report", cancellationToken: token);
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root], TimeSpan.FromSeconds(3),
            new PreparedSession(client, connection, subscription));
        var initial = watch.NextAsync(token);
        Assert.Same(broker.Request.Task, await Task.WhenAny(initial, broker.Request.Task).WaitAsync(token));

        // Registered after the watch handler, so delivery proves the report was processed.
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += _ =>
        {
            delivered.TrySetResult();
            return Task.CompletedTask;
        };
        var first = Task.WhenAny(initial, delivered.Task);
        await broker.ReportAsync("""{"print":{"ipcam":{"ipcam_dev":"1"},"lights_report":[]}}""", token);
        Assert.Same(delivered.Task, await first.WaitAsync(token));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => initial);
        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Silence_after_the_first_change_has_no_deadline_and_can_be_cancelled()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root], TimeSpan.FromSeconds(3));
        using var limit = new CancellationTokenSource(Limit);
        var initial = watch.NextAsync(limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(Hms(), limit.Token);
        Assert.Equal("clear", Source(await initial).State);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.NextAsync(stop.Token));
        Assert.Equal(stop.Token, canceled.CancellationToken);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(65)]
    public async Task Delivered_changes_are_drained_in_order_before_disconnect_or_queue_overflow(int count)
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(DeviceId, AccessCode);
        var client = new MqttClientFactory().CreateMqttClient();
        await using var watch = new BambuWatch(new Current(), broker.Port, [broker.Root], mqttClient: client);
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var initial = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync("""{"print":{"mc_percent":0}}""", token);
        Assert.Equal(0, Status(await initial).ProgressPercent);

        int received = 0;
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += _ =>
        {
            if (Interlocked.Increment(ref received) == count)
                delivered.TrySetResult();
            return Task.CompletedTask;
        };
        for (int i = 1; i <= count; i++)
            await broker.ReportAsync($$$"""{"print":{"mc_percent":{{{i}}}}}""", token);
        await delivered.Task.WaitAsync(token);
        // Overflow must be reported even when the MQTT session is still connected.
        if (count <= 64)
            await broker.StopAsync();
        for (int i = 1; i <= Math.Min(count, 64); i++)
            Assert.Equal(i, Status(await watch.NextAsync(token)).ProgressPercent);
        var error = await Assert.ThrowsAsync<IOException>(() => watch.NextAsync(token));
        Assert.Contains(count > 64 ? "队列" : "断开", error.Message);
        Assert.DoesNotContain(DeviceId, error.ToString());
        Assert.DoesNotContain(AccessCode, error.ToString());
        Assert.Equal(1, broker.ConnectCount);
    }

    private static async Task SendUnrelatedReportsAsync(BrokerPrinter broker, IMqttClient client, CancellationToken token)
    {
        const string other = "device/OTHER/report";
        await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(other).Build(), token);
        await broker.ReportAsync("""{"print":{"gcode_state":"IDLE"}}""", token, topic: other);
        await broker.ReportAsync("""{"print":{"command":"pause","gcode_state":"PAUSE"}}""", token);
        await broker.ReportAsync("""{"print":{"ipcam":{"ipcam_dev":"1"}}}""", token);
        await broker.ReportAsync("""{"print":{"lights_report":[],"hms":[{}]}}""", token);
    }

    private static string Hms(params string[] rows) => $$$"""{"print":{"msg":1,"hms":[{{{string.Join(',', rows)}}}]}}""";

    private static string Payload(PrinterObservation observation, string type, string id = "printer") =>
        observation.Entities.Single(entity => entity.Id == id).Components.Single(c => c.Type == type).PayloadJson;

    private static BambuErrorSource Source(PrinterObservation observation, string name = "hms") =>
        JsonSerializer.Deserialize(Payload(observation, "bambu.errors"), BambuErrorsJson.Default.BambuErrorObservation)!
            .Sources.Single(source => source.Source == name);

    private static BambuTemperature Reading(PrinterObservation observation, string id) =>
        JsonSerializer.Deserialize(Payload(observation, "bambu.temperature", id), BambuTemperatureJson.Default.BambuTemperature);

    [Fact]
    public async Task X2D_watch_reports_path_changes_without_using_fallback_names_for_identity()
    {
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, AccessCode);
        using var timeout = new CancellationTokenSource(Limit);
        var token = timeout.Token;
        await using var watch = new BambuWatch(new Current(serial), broker.Port, [broker.Root]);
        var first = watch.NextAsync(token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync("""
            {"print":{"msg":0,"task_id":71,"gcode_state":"RUNNING","plate_idx":1,"subtask_name":"pair","gcode_file":"plate_1.gcode"}}
            """, token);
        var original = Status(await first);
        Assert.NotNull(original.Job?.Constraints?.ProjectKey);
        await broker.ReportAsync("""{"print":{"msg":1,"gcode_file":"private/next.gcode"}}""", token);
        var next = Status(await watch.NextAsync(token));
        Assert.Equal("pair", next.JobName);
        Assert.NotNull(next.Job?.Constraints?.ProjectKey);
        Assert.NotEqual(original.Job.Constraints.ProjectKey, next.Job.Constraints.ProjectKey, StringComparer.Ordinal);
        await broker.ReportAsync("""{"print":{"msg":1,"task_id":72,"subtask_name":null}}""", token);
        var replaced = Status(await watch.NextAsync(token));
        Assert.Equal("private/next.gcode", replaced.JobName);
        Assert.NotNull(replaced.Job?.Constraints);
        Assert.Null(replaced.Job.Constraints.Title);
        Assert.Null(replaced.Job.Constraints.ProjectKey);
        Assert.Null(replaced.Job.Constraints.Plate);
    }

    private static PrintStatus Status(PrinterObservation observation) =>
        JsonSerializer.Deserialize(Payload(observation, "faber.print-status"), ComponentJson.Default.PrintStatus)!;

    // Reuse the broker's acknowledgements. The watch still publishes its own pushall
    // and handles the response on the live client owned by the test.
    private sealed class PreparedSession(IMqttClient client, MqttClientConnectResult connection,
        MqttClientSubscribeResult subscription) : IMqttClient
    {
        public Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(connection);

        public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Assert.Single(subscription.Items).TopicFilter.Topic, Assert.Single(options.TopicFilters).Topic);
            return Task.FromResult(subscription);
        }

        public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
            => client.PublishAsync(applicationMessage, cancellationToken);

        public event Func<MqttApplicationMessageReceivedEventArgs, Task> ApplicationMessageReceivedAsync
        {
            add => client.ApplicationMessageReceivedAsync += value;
            remove => client.ApplicationMessageReceivedAsync -= value;
        }

        public event Func<MqttClientDisconnectedEventArgs, Task> DisconnectedAsync
        {
            add => client.DisconnectedAsync += value;
            remove => client.DisconnectedAsync -= value;
        }

        public event Func<MqttClientConnectedEventArgs, Task> ConnectedAsync
        {
            add => client.ConnectedAsync += value;
            remove => client.ConnectedAsync -= value;
        }

        public event Func<MqttClientConnectingEventArgs, Task> ConnectingAsync
        {
            add => client.ConnectingAsync += value;
            remove => client.ConnectingAsync -= value;
        }

        public event Func<InspectMqttPacketEventArgs, Task> InspectPacketAsync
        {
            add => client.InspectPacketAsync += value;
            remove => client.InspectPacketAsync -= value;
        }

        public bool IsConnected => client.IsConnected;
        public MqttClientOptions Options => client.Options;
        public Task DisconnectAsync(MqttClientDisconnectOptions options, CancellationToken cancellationToken = default)
            => client.DisconnectAsync(options, cancellationToken);
        public Task PingAsync(CancellationToken cancellationToken = default) => client.PingAsync(cancellationToken);
        public Task SendEnhancedAuthenticationExchangeDataAsync(MqttEnhancedAuthenticationExchangeData data, CancellationToken cancellationToken = default)
            => client.SendEnhancedAuthenticationExchangeDataAsync(data, cancellationToken);
        public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default)
            => client.UnsubscribeAsync(options, cancellationToken);

        public void Dispose()
        {
            // The test owns the client, including when session setup fails.
        }
    }

    private sealed class Current(string serial = DeviceId) : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey)
        {
            Assert.Equal(BambuLanDriver.DriverKey, expectedDriverKey);
            return new("bench", new("127.0.0.1", serial));
        }

        public string ReadCredential(string expectedDriverKey)
        {
            Assert.Equal(BambuLanDriver.DriverKey, expectedDriverKey);
            return AccessCode;
        }
    }
}
