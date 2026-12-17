using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using SuperCli;

namespace Faber.Tests;

[Collection("Access code environment")]
public sealed class PrinterProbeTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-probe-");

    [Fact]
    public async Task Broker_requires_verified_serial_and_new_report_after_credential_repair()
    {
        const string serial = "TEST123";
        const string code = "testcode";
        await using var broker = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), deadline.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", null);

        async Task<ConnectionReading> PollAsync()
        {
            hub.Poll(api.ProbeAsync, deadline.Token);
            await hub.DrainAsync().WaitAsync(deadline.Token);
            return hub.Connection(printer);
        }

        Assert.Equal("unconfigured", (await PollAsync()).State);
        printer = registry.SetConnection("bench", "lan", "127.0.0.1", "OTHER");
        printer = registry.SetAccessCode(printer, code);
        Assert.Equal("certificateError", (await PollAsync()).Error!.Code);
        Assert.False(broker.ReceivedConnect);
        printer = registry.SetConnection("bench", "lan", "127.0.0.1", serial);
        printer = registry.SetAccessCode(printer, "wrong-code");
        Assert.Equal("authenticationFailed", (await PollAsync()).Error!.Code);
        Assert.Equal(0, broker.RequestCount);

        printer = registry.SetAccessCode(printer, code);
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","mc_percent":12}}""",
            deadline.Token, retain: true);
        var recovering = PollAsync();
        await broker.Request.Task.WaitAsync(deadline.Token);
        Assert.Equal("unknown", hub.Connection(printer).State);
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"IDLE","mc_percent":0}}""", deadline.Token);
        Assert.Equal("online", (await recovering).State);

        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "both", Topics: ["printer.connection", "printer.progress"]));
        Assert.True(client.Queue.Reader.TryRead(out _));
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        Assert.Equal(0, frame.Data!["progress"]!.Value.GetProperty("percent").GetInt32());

        File.Delete(Path.Combine(home.FullName, "credentials.json"));
        clock.Advance(2);
        Assert.Equal("missingCredential", (await PollAsync()).Error!.Code);
        Assert.Equal(1, broker.RequestCount);
    }

    [Fact]
    public async Task Repeated_malformed_status_is_classified_before_the_host_deadline()
    {
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", "TEST123", "testcode");
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var hub = new StateHub(() => registry.List(), TimeProvider.System);
        hub.Poll(api.ProbeAsync, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        var drained = hub.DrainAsync();
        while (!drained.IsCompleted)
        {
            await broker.ReportAsync("""{"print":{"command":"push_status","gcode_state":""", limit.Token);
            await Task.Delay(500, limit.Token);
        }
        await drained;
        Assert.Equal(2, broker.RequestCount);
        Assert.Equal("error", hub.Connection(printer).State);
        Assert.Equal("protocolError", hub.Connection(printer).Error!.Code);
    }

    [Theory]
    [InlineData("noise")]
    [InlineData("cancel")]
    [InlineData("recover")]
    [InlineData("invalid")]
    public async Task Only_invalid_live_status_without_recovery_counts_as_protocol_failure(string mode)
    {
        const string malformed = """{"print":{"command":"push_status","gcode_state":42}}""";
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await broker.ReportAsync(malformed, limit.Token, retain: true);
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", "TEST123", "testcode", broker.Port,
            [broker.Root], ["status"], limit.Token, TimeSpan.FromSeconds(3));
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync("""{"print":{"command":"pause","result":"success"}}""", limit.Token);
        await broker.ReportAsync("""{"info":{"command":"get_version"}}""", limit.Token);
        await broker.ReportAsync(malformed, limit.Token, topic: "device/OTHER/report");
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":1,"ams":{}}}""", limit.Token);
        if (mode == "noise")
        {
            await Assert.ThrowsAsync<TimeoutException>(() => read);
            return;
        }
        await broker.ReportAsync(malformed, limit.Token);
        if (mode == "recover")
        {
            await broker.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"IDLE"}}""", limit.Token);
            await read;
        }
        else if (mode == "cancel")
        {
            await limit.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<MqttRequestException>(() => read);
            Assert.Equal(ProbeFailure.Protocol, failure.Failure);
        }
    }

    [Theory]
    [InlineData("""{"print":{"command":"push_status","msg":0,"total_layer_num":8}}""")]
    [InlineData("""{"print":{"command":"push_status","msg":0,"mc_remaining_time":0}}""")]
    [InlineData("""{"print":{"command":"push_status","msg":0,"subtask_name":"sample"}}""")]
    public async Task Live_partial_status_is_usable_without_a_state_field(string report)
    {
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", "TEST123", "testcode", broker.Port,
            [broker.Root], ["status"], limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(report, limit.Token);
        Assert.Equal("partial", Assert.Single((await read).Sections).Coverage);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    public async Task Same_round_partial_reports_update_http_and_online_snapshot(bool http, int kind)
    {
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var mqtt = new MqttClientFactory().CreateMqttClient();
        await using var app = Build(broker, mqtt);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", "TEST123", "testcode");
        var grants = new ClientGrants(home.FullName, TimeProvider.System);
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(), grants, limit.Token);
        var read = http ? ReadStatusAsync(api, grants, printer) : ReadSnapshotAsync(api, registry, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);

        // The client's handlers run in registration order. Wait for the parser, not a timer.
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mqtt.ApplicationMessageReceivedAsync += _ =>
        {
            processed.TrySetResult();
            return Task.CompletedTask;
        };
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":1,"mc_percent":11,"layer_num":2}}""", limit.Token);
        await processed.Task.WaitAsync(limit.Token);
        Assert.False(read.IsCompleted);
        await broker.ReportAsync($$$"""{"print":{"command":"push_status","msg":{{{kind}}},"mc_percent":53,"total_layer_num":40}}""", limit.Token);
        var data = await read.WaitAsync(limit.Token);
        Assert.Equal(53, data.GetProperty(http ? "progressPercent" : "percent").GetInt32());
        Assert.Equal(40, data.GetProperty("totalLayers").GetInt32());
        if (kind == 0) Assert.Equal(JsonValueKind.Null, data.GetProperty("layer").ValueKind);
        else Assert.Equal(2, data.GetProperty("layer").GetInt32());
    }

    private static async Task<JsonElement> ReadStatusAsync(PrinterApi api, ClientGrants grants, RegisteredPrinter printer)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/api/v1/printers/{printer.Id}/status";
        context.Request.Headers.Authorization = "Bearer " + grants.Exchange(grants.Issue("test").Code, out _)!.AccessToken;
        using var body = new MemoryStream();
        context.Response.Body = body;
        await api.HandleAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
        using var document = JsonDocument.Parse(body.ToArray());
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> ReadSnapshotAsync(PrinterApi api, PrinterRegistry registry, CancellationToken token)
    {
        var hub = new StateHub(() => registry.List(), TimeProvider.System);
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "both", Topics: ["printer.connection", "printer.progress"]));
        hub.Poll(api.ProbeAsync, token);
        await hub.DrainAsync();
        Assert.Equal("subscribed", (await client.Queue.Reader.ReadAsync(token)).Type);
        var initial = await client.Queue.Reader.ReadAsync(token);
        Assert.Equal("unknown", initial.Data!["connection"]!.Value.GetProperty("state").GetString());
        var online = await client.Queue.Reader.ReadAsync(token);
        Assert.Equal("snapshot", online.Type);
        Assert.Equal("online", online.Data!["connection"]!.Value.GetProperty("state").GetString());
        return online.Data["progress"]!.Value;
    }

    [Fact]
    public async Task Host_stop_while_the_driver_waits_for_a_valid_report_is_not_a_transport_failure()
    {
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var stop = new CancellationTokenSource();
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", "TEST123", "testcode");
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), stop.Token);
        var hub = new StateHub(() => registry.List(), TimeProvider.System);
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "both", Topics: ["printer.connection", "printer.progress"]));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        hub.Poll(async (p, token) =>
        {
            Interlocked.Increment(ref calls);
            await start.Task.WaitAsync(token);
            return await api.ProbeAsync(p, token);
        }, stop.Token);

        // Cancellation is LIFO. Pause propagation between the API deadline and the feed's linked source.
        using var release = new ManualResetEventSlim();
        using var hold = stop.Token.Register(() => release.Wait(limit.Token));
        start.SetResult();
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":""", limit.Token);
        var cancel = stop.CancelAsync();
        try
        {
            await hub.DrainAsync().WaitAsync(limit.Token);
        }
        finally
        {
            release.Set();
            await cancel;
        }
        Assert.Equal("unknown", hub.Connection(printer).State);
        Assert.Equal(1, calls);
        Assert.Equal(1, broker.RequestCount);
        Assert.Equal("subscribed", (await client.Queue.Reader.ReadAsync(limit.Token)).Type);
        Assert.Equal("snapshot", (await client.Queue.Reader.ReadAsync(limit.Token)).Type);
        Assert.False(client.Queue.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Silent_probe_deadline_reconnects_and_accepts_the_next_report_while_host_is_running()
    {
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", "TEST123", "testcode");
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var hub = new StateHub(() => registry.List(), TimeProvider.System);
        hub.Poll(api.ProbeAsync, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        Assert.Equal("unknown", hub.Connection(printer).State);
        await broker.SecondRequest.Task.WaitAsync(limit.Token);
        Assert.Equal("reconnecting", hub.Connection(printer).State);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"IDLE"}}""", limit.Token);
        await hub.DrainAsync().WaitAsync(limit.Token);
        Assert.Equal("online", hub.Connection(printer).State);
        Assert.Equal(2, broker.RequestCount);
    }

    [Fact]
    public async Task Service_reuses_submission_then_tracks_external_reprints_over_fresh_broker_connections()
    {
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", serial, "testcode");
        registry.Accept(printer, "job-submit", new("accepted", "ok", "701", new("same", "700")));
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "j", Topics: ["printer.job"]));
        Assert.Equal("subscribed", (await client.Queue.Reader.ReadAsync(limit.Token)).Type);

        async Task<JsonElement> SampleAsync(int task, string state, int error = 0)
        {
            clock.Advance(2);
            hub.Poll(api.ProbeAsync, limit.Token);
            var request = await broker.JobRequests.Reader.ReadAsync(limit.Token);
            Assert.Contains("pushall", request.ConvertPayloadToString(), StringComparison.Ordinal);
            await broker.ReportAsync($$$"""
                {"print":{"msg":0,"printer_type":"N6","task_id":{{{task}}},"gcode_state":"{{{state}}}","print_error":{{{error}}},
                "subtask_name":"same","print_type":"local","plate_idx":1,"gcode_file":"Metadata/plate_1.gcode","s_obj":[]}}
                """, limit.Token);
            await hub.DrainAsync().WaitAsync(limit.Token);
            var frame = await client.Queue.Reader.ReadAsync(limit.Token);
            if (frame.Data!["job"] is not { } job) return default;
            Assert.DoesNotContain("testcode", job.GetRawText(), StringComparison.Ordinal);
            return job;
        }

        Assert.Equal("job-submit", (await SampleAsync(701, "RUNNING")).GetProperty("jobId").GetString());
        Assert.Equal("completed", (await SampleAsync(701, "FINISH")).GetProperty("result").GetString());
        var external = (await SampleAsync(702, "RUNNING")).GetProperty("jobId").GetString();
        Assert.StartsWith("job-", external, StringComparison.Ordinal);
        Assert.NotEqual("job-submit", external, StringComparer.Ordinal);
        Assert.Equal(external, registry.Get("bench").Association!.JobId);
        Assert.Equal(JsonValueKind.Undefined, (await SampleAsync(701, "FAILED", 50348044)).ValueKind);
        Assert.Equal(external, registry.Get("bench").Association!.JobId);
        Assert.Equal(JsonValueKind.Null, (await SampleAsync(702, "FAILED")).GetProperty("result").ValueKind);
        var ended = await SampleAsync(702, "FAILED", 50348044);
        Assert.Equal("terminated", ended.GetProperty("result").GetString());
        Assert.Equal(external, ended.GetProperty("jobId").GetString());
        Assert.NotEqual(external, (await SampleAsync(703, "RUNNING")).GetProperty("jobId").GetString(), StringComparer.Ordinal);
        Assert.Equal(7, broker.RequestCount);
    }

    [Theory]
    [InlineData(50348034, 50348044, ""","gcode_file":"" """)]
    [InlineData(50348044, 50348034, ""","gcode_file":"" """)]
    [InlineData(50348034, 50348044, ""","gcode_file":"   " """)]
    [InlineData(50348044, 50348034, ""","gcode_file":null """)]
    [InlineData(50348034, 50348044, "")]
    [InlineData(50348044, 50348034, "")]
    public async Task Missing_file_cannot_hide_conflicting_end_reports_from_subscribers(int first, int last, string file)
    {
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", serial, "testcode");
        registry.Accept(printer, "job-submit", new("accepted", "ok", "71", new("pair", "70")));
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "j", Topics: ["printer.job"]));
        Assert.Equal("subscribed", (await client.Queue.Reader.ReadAsync(limit.Token)).Type);

        async Task<JsonElement> SampleAsync(params string[] frames)
        {
            clock.Advance(3);
            hub.Poll(api.ProbeAsync, limit.Token);
            var request = await broker.JobRequests.Reader.ReadAsync(limit.Token);
            Assert.Contains("pushall", request.ConvertPayloadToString(), StringComparison.Ordinal);
            foreach (var frame in frames) await broker.ReportAsync(frame, limit.Token);
            await hub.DrainAsync().WaitAsync(limit.Token);
            var job = (await client.Queue.Reader.ReadAsync(limit.Token)).Data!["job"]!.Value;
            Assert.Equal("job-submit", job.GetProperty("jobId").GetString());
            Assert.Equal("71", job.GetProperty("deviceTaskId").GetString());
            return job;
        }

        static string Report(int msg, string state, int code, string member) => $$$"""
            {"print":{"msg":{{{msg}}},"task_id":71,"gcode_state":"{{{state}}}","subtask_name":"pair",
            "plate_idx":1,"print_type":"local","print_error":{{{code}}}{{{member}}}}}
            """;

        const string path = ""","gcode_file":"Metadata/plate_1.gcode" """;
        await SampleAsync(Report(0, "RUNNING", 0, path));
        var end = await SampleAsync(Report(1, "FAILED", first, path), Report(0, "FAILED", last, file));
        Assert.Equal("ended", end.GetProperty("phase").GetString());
        Assert.Null(end.GetProperty("result").GetString());
        var recheck = await SampleAsync(Report(0, "FAILED", last, path));
        Assert.Equal("endedUnknown", recheck.GetProperty("result").GetString());
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("pathAfterGap")]
    [InlineData("pathBeforeGap")]
    [InlineData("pathAndCancel")]
    [InlineData("idle")]
    [InlineData("otherActive")]
    [InlineData("numberGap")]
    [InlineData("numberGapWithin")]
    [InlineData("numberOnly")]
    [InlineData("switchBack")]
    [InlineData("pathOnly")]
    [InlineData("numberRoundTrip")]
    [InlineData("equivalent")]
    [InlineData("missing")]
    public async Task Project_boundaries_apply_to_existing_and_new_subscribers(string scenario)
    {
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", serial, "testcode");
        registry.Accept(printer, "job-submit", new("accepted", "ok", "71", new("pair", "70")));
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "j", Topics: ["printer.job"]));
        Assert.Equal("subscribed", (await client.Queue.Reader.ReadAsync(limit.Token)).Type);

        async Task<JsonElement> SampleAsync(params string[] frames)
        {
            clock.Advance(3);
            hub.Poll(api.ProbeAsync, limit.Token);
            var request = await broker.JobRequests.Reader.ReadAsync(limit.Token);
            Assert.Contains("pushall", request.ConvertPayloadToString(), StringComparison.Ordinal);
            foreach (var frame in frames) await broker.ReportAsync(frame, limit.Token);
            await hub.DrainAsync().WaitAsync(limit.Token);
            var newcomer = new Subscriber();
            hub.Apply(newcomer, new("subscribe", "2", SubId: "n", Topics: ["printer.job"]));
            Assert.Equal("subscribed", (await newcomer.Queue.Reader.ReadAsync(limit.Token)).Type);
            var snapshot = (await newcomer.Queue.Reader.ReadAsync(limit.Token)).Data!["job"]!.Value;
            if (scenario is not ("equivalent" or "missing") || broker.RequestCount < 3)
            {
                Assert.True(client.Queue.Reader.TryRead(out var update), snapshot.GetRawText());
                Assert.Equal(snapshot.GetRawText(), update.Data!["job"]!.Value.GetRawText());
            }
            Assert.False(client.Queue.Reader.TryPeek(out _));
            hub.Disconnect(newcomer);
            return snapshot;
        }

        await CheckProjectAsync(scenario, SampleAsync, registry, limit.Token);
    }

    private async Task CheckProjectAsync(string scenario, Func<string[], Task<JsonElement>> sample, PrinterRegistry registry, CancellationToken token)
    {
        Task<JsonElement> SampleAsync(params string[] reports) => sample(reports);

        static string Failed(string file, int error = 0) => $$$"""
            {"print":{"msg":0,"task_id":71,"gcode_state":"FAILED","subtask_name":null,
            "plate_idx":1,"print_type":"local","print_error":{{{error}}},"gcode_file":"{{{file}}}","s_obj":null}}
            """;

        var start = await SampleAsync("""
            {"print":{"msg":0,"task_id":71,"gcode_state":"RUNNING","subtask_name":"pair","plate_idx":1,
            "print_type":"local","s_obj":[12],"gcode_file":"Metadata/plate_1.gcode"}}
            """);
        Assert.Equal("job-submit", start.GetProperty("jobId").GetString());
        Assert.Equal(12, start.GetProperty("skippedObjectIds")[0].GetInt32());
        const string other = "private/other.gcode";
        const string original = "Metadata/plate_1.gcode";
        const string gap = """{"print":{"msg":1,"task_id":null,"gcode_state":"FAILED","print_error":50348034}}""";
        if (scenario != "pathAndCancel")
        {
            var end = await SampleAsync(Failed(original, 50348044));
            Assert.Equal("terminated", end.GetProperty("result").GetString());
        }
        if (scenario == "numberGap")
            await SampleAsync("""{"print":{"msg":0,"task_id":null,"gcode_state":"FAILED","print_error":50348034}}""");
        var final = scenario switch
        {
            "path" => await SampleAsync(Failed(other)),
            "pathAfterGap" => await SampleAsync(
                """{"print":{"msg":1,"task_id":71,"gcode_state":"FAILED","gcode_file":""}}""", Failed(other)),
            "pathBeforeGap" => await SampleAsync(
                """{"print":{"msg":1,"task_id":71,"gcode_state":"FAILED","gcode_file":"private/other.gcode"}}""", Failed("")),
            "pathAndCancel" => await SampleAsync(
                """{"print":{"msg":1,"task_id":71,"gcode_state":"FAILED","print_error":50348034,"gcode_file":"plate_1.gcode"}}""",
                Failed(other, 50348044)),
            "idle" => await SampleAsync("""{"print":{"msg":1,"gcode_state":"IDLE","task_id":0}}""", Failed(original)),
            "otherActive" => await SampleAsync("""{"print":{"msg":1,"gcode_state":"RUNNING","task_id":72}}""", Failed(original)),
            "numberGapWithin" => await SampleAsync(gap, Failed(original)),
            "numberOnly" => await SampleAsync("""{"print":{"msg":1,"task_id":null}}""", Failed(original)),
            "switchBack" => await SampleAsync(
                """{"print":{"msg":1,"task_id":71,"gcode_file":"private/other.gcode"}}""", Failed(original)),
            "pathOnly" => await SampleAsync(
                """{"print":{"msg":1,"gcode_file":"private/other.gcode"}}""", Failed("")),
            "numberRoundTrip" => await SampleAsync(
                """{"print":{"msg":1,"task_id":71}}""", """{"print":{"msg":1,"task_id":72}}""", Failed(original)),
            "equivalent" => await SampleAsync(Failed("/data/Metadata/plate_1.gcode")),
            "missing" => await SampleAsync(Failed("")),
            _ => await SampleAsync(Failed(original))
        };
        Assert.DoesNotContain(other, final.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(other, await File.ReadAllTextAsync(Path.Combine(home.FullName, "printers.json"), token), StringComparison.Ordinal);
        AssertProject(scenario, registry, final);
    }

    private static void AssertProject(string scenario, PrinterRegistry registry, JsonElement final)
    {
        if (scenario is "equivalent" or "missing")
        {
            Assert.Equal("job-submit", final.GetProperty("jobId").GetString());
            Assert.Equal("terminated", final.GetProperty("result").GetString());
            Assert.Equal(12, final.GetProperty("skippedObjectIds")[0].GetInt32());
            return;
        }
        Assert.Null(final.GetProperty("jobId").GetString());
        Assert.Null(final.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, final.GetProperty("skippedObjectIds").ValueKind);
        Assert.Equal(scenario == "pathAndCancel" ? 50348044 : 0, final.GetProperty("errorCode").GetInt32());
        if (scenario is not ("numberGap" or "numberGapWithin" or "numberOnly" or "pathOnly"))
            Assert.Null(registry.Get("bench").Association!.JobId);
    }

    [Theory]
    [InlineData("foreign-number")]
    [InlineData("foreign-number-bare")]
    [InlineData("foreign-plate-path")]
    [InlineData("foreign-plate-path-first")]
    [InlineData("foreign-plate-supplement")]
    [InlineData("foreign-number-supplement")]
    [InlineData("fault-interleaved")]
    [InlineData("cancel-interleaved")]
    [InlineData("fault-interleaved-cleared")]
    [InlineData("cancel-interleaved-cleared")]
    [InlineData("fault-first")]
    [InlineData("cancel-first")]
    [InlineData("fault-cleared")]
    [InlineData("cancel-cleared")]
    [InlineData("foreign-plate")]
    [InlineData("foreign-plate-first")]
    [InlineData("foreign-plate-bare")]
    [InlineData("foreign-plate-middle")]
    [InlineData("idle")]
    [InlineData("idle-renamed")]
    [InlineData("replacement")]
    [InlineData("fault-sparse-path")]
    [InlineData("cancel-sparse-path")]
    [InlineData("fault-sparse")]
    [InlineData("cancel-sparse")]
    [InlineData("fault-sparse-interleaved")]
    [InlineData("cancel-sparse-interleaved")]
    [InlineData("fault-sparse-cleared")]
    [InlineData("cancel-sparse-cleared")]
    [InlineData("sparse-replacement")]
    [InlineData("sparse-idle")]
    [InlineData("fault-sparse-early")]
    [InlineData("cancel-sparse-early")]
    [InlineData("fault-sparse-early-cleared")]
    [InlineData("cancel-sparse-early-cleared")]
    [InlineData("fault-sparse-early-interleaved")]
    [InlineData("cancel-sparse-early-interleaved")]
    [InlineData("early-replacement")]
    [InlineData("early-idle")]
    public async Task Continuity_after_interleaved_deltas_matches_registry_and_both_subscriptions(string scenario)
    {
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", serial, "testcode");
        registry.Accept(printer, "job-submit", new("accepted", "ok", "71", new("pair", "70")));
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var existing = SubscribeJobAndProgress(hub);
        JsonElement? previousJob = null;
        async Task<JsonElement> SampleAsync(int percent, params string[] frames)
        {
            clock.Advance(3);
            hub.Poll(api.ProbeAsync, limit.Token);
            var request = await broker.JobRequests.Reader.ReadAsync(limit.Token);
            Assert.Contains("pushall", request.ConvertPayloadToString(), StringComparison.Ordinal);
            foreach (var frame in frames) await broker.ReportAsync(frame, limit.Token);
            await hub.DrainAsync().WaitAsync(limit.Token);
            var newcomer = SubscribeJobAndProgress(hub);
            Assert.True(newcomer.Queue.Reader.TryRead(out var snapshot));
            Assert.True(existing.Queue.Reader.TryRead(out var update));
            Assert.Equal("snapshot", snapshot.Type);
            Assert.Equal(percent, update.Data!["progress"]!.Value.GetProperty("percent").GetInt32());
            Assert.Equal(percent, snapshot.Data!["progress"]!.Value.GetProperty("percent").GetInt32());
            var job = snapshot.Data["job"]!.Value;
            if (update.Data.TryGetValue("job", out var changed))
                Assert.Equal(job.GetRawText(), changed!.Value.GetRawText());
            else
                AssertSameJob(previousJob!.Value, job);
            previousJob = job;
            Assert.False(existing.Queue.Reader.TryPeek(out _));
            hub.Disconnect(newcomer);
            Assert.Equal(registry.Get("bench").Association!.JobId, job.GetProperty("jobId").GetString());
            return job;
        }

        await CheckContinuityAsync(scenario, SampleAsync);
        Assert.Equal(4, broker.RequestCount);
    }

    private static Subscriber SubscribeJobAndProgress(StateHub hub)
    {
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "j", Topics: ["printer.job", "printer.progress"]));
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        Assert.Equal("subscribed", frame.Type);
        return client;
    }

    private static void AssertSameJob(JsonElement previous, JsonElement current)
    {
        foreach (var property in current.EnumerateObject())
        {
            if (property.Name != "observedAt")
                Assert.Equal(previous.GetProperty(property.Name).GetRawText(), property.Value.GetRawText());
        }
    }

    private static async Task CheckContinuityAsync(string scenario, Func<int, string[], Task<JsonElement>> sample)
    {
        Task<JsonElement> SampleAsync(int percent, params string[] frames) => sample(percent, frames);
        const string active = """{"print":{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"RUNNING"}}""";
        const string idle = """{"print":{"msg":1,"task_id":0,"gcode_state":"IDLE"}}""";
        const string foreign = """{"print":{"msg":1,"task_id":72,"gcode_state":"FAILED","print_error":50348034}}""";
        const string plate = """
            {"print":{"msg":1,"task_id":71,"plate_idx":2,"subtask_name":"pair","gcode_state":"FAILED",
            "gcode_file":"Metadata/plate_2.gcode","print_error":50348034}}
            """;
        string title = scenario == "idle-renamed" ? "fresh" : "pair";
        int task = scenario is "replacement" or "sparse-replacement" or "early-replacement" ? 72 : 71;
        string Full(int percent) => $$$"""
            {"print":{"msg":0,"task_id":{{{(percent == 1 ? 71 : task)}}},"gcode_state":"{{{(percent == 100 ? "FINISH" : "RUNNING")}}}",
            "subtask_name":"{{{(percent == 1 ? "pair" : title)}}}","plate_idx":1,"gcode_file":"Metadata/plate_1.gcode",
            "mc_percent":{{{percent}}},"print_type":"local","s_obj":{{{(percent == 1 ? "[12]" : "null")}}}}}
            """;
        var start = await SampleAsync(1, Full(1));
        Assert.Equal("job-submit", start.GetProperty("jobId").GetString());
        Assert.Equal(12, start.GetProperty("skippedObjectIds")[0].GetInt32());
        const string pathOnly = """{"print":{"msg":1,"task_id":71,"gcode_file":"Metadata/plate_1.gcode","gcode_state":"RUNNING"}}""";
        if (scenario.StartsWith("fault-", StringComparison.Ordinal) || scenario.StartsWith("cancel-", StringComparison.Ordinal))
        {
            await CheckStopAsync(scenario, sample, active, foreign, plate);
            return;
        }
        var next = scenario switch
        {
            "foreign-plate-supplement" => await SampleAsync(47, pathOnly, plate, PlateUpdate, PlateUpdate, Full(47)),
            "foreign-number-supplement" => await SampleAsync(47, pathOnly, foreign, NumberUpdate, Full(47)),
            "foreign-plate-path" => await SampleAsync(47, pathOnly, plate, Full(47)),
            "foreign-plate-path-first" => await SampleAsync(47, plate, pathOnly, Full(47)),
            "foreign-number-bare" => await SampleAsync(47, """{"print":{"msg":1,"task_id":71,"gcode_state":"RUNNING"}}""", foreign, Full(47)),
            "foreign-number" => await SampleAsync(47, active, foreign, Full(47)),
            "foreign-plate" => await SampleAsync(47, active, plate, Full(47)),
            "foreign-plate-bare" => await SampleAsync(47, """{"print":{"msg":1,"task_id":71,"gcode_state":"RUNNING"}}""", plate, Full(47)),
            "foreign-plate-middle" => await SampleAsync(47, plate, """{"print":{"msg":1,"task_id":71,"gcode_state":"RUNNING"}}""", Full(47)),
            "foreign-plate-first" => await SampleAsync(47, plate, Full(47)),
            "replacement" => await SampleAsync(47, active, Full(47)),
            "sparse-replacement" => await SampleAsync(47, SparseStop, Cause(50348034), Full(47)),
            "early-replacement" => await SampleAsync(47, EarlyPlate, SparseStop, Cause(50348034), EarlyPlate, Full(47)),
            "early-idle" => await SampleAsync(47, EarlyPlate, SparseStop, Cause(50348034), idle, EarlyPlate, Full(47)),
            "sparse-idle" => await SampleAsync(47, SparseStop, Cause(50348034), idle, Full(47)),
            _ => await SampleAsync(47, idle, Full(47))
        };
        var id = next.GetProperty("jobId").GetString();
        Assert.NotNull(id);
        bool same = scenario.StartsWith("foreign", StringComparison.Ordinal);
        Assert.Equal(same, id == "job-submit");
        Assert.Equal(task == 71 ? "71" : "72", next.GetProperty("deviceTaskId").GetString());
        Assert.Null(next.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("errorCode").ValueKind);
        Assert.Equal(id, (await SampleAsync(62, Full(62))).GetProperty("jobId").GetString());
        var end = await SampleAsync(100, Full(100));
        Assert.Equal(id, end.GetProperty("jobId").GetString());
        Assert.Equal("completed", end.GetProperty("result").GetString());
        AssertContinuitySkips(same, end);
    }

    private static void AssertContinuitySkips(bool same, JsonElement end)
    {
        if (same) Assert.Equal(12, end.GetProperty("skippedObjectIds")[0].GetInt32());
        else Assert.Equal(JsonValueKind.Null, end.GetProperty("skippedObjectIds").ValueKind);
    }

    private const string PlateUpdate = """{"print":{"msg":1,"task_id":71,"plate_idx":2,"print_error":0,"mc_percent":99}}""";
    private const string NumberUpdate = """{"print":{"msg":1,"task_id":72,"bed_temper":29}}""";

    private const string EarlyPlate = """{"print":{"msg":1,"task_id":71,"plate_idx":2,"bed_temper":29}}""";
    private const string SparseStop = """{"print":{"msg":1,"task_id":71,"gcode_state":"FAILED","subtask_name":"pair","print_error":0}}""";

    private static string Cause(int code) => $$$"""{"print":{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{{code}}}}}""";

    private static async Task CheckStopAsync(string scenario, Func<int, string[], Task<JsonElement>> sample,
        string active, string foreign, string plate)
    {
        bool fault = scenario.StartsWith("fault", StringComparison.Ordinal);
        bool cleared = scenario.EndsWith("cleared", StringComparison.Ordinal);
        int first = fault ? 50348034 : 50348044;
        int last = fault ? 50348044 : 50348034;
        string delta = $$$"""
            {"print":{"msg":1,"task_id":71,"gcode_state":"FAILED","plate_idx":1,"print_error":{{{first}}}}}
            """;
        static string Full(int percent, int code) => $$$"""
            {"print":{"msg":0,"task_id":71,"subtask_name":"pair","plate_idx":1,"gcode_file":"Metadata/plate_1.gcode",
            "gcode_state":"FAILED","mc_percent":{{{percent}}},"print_error":{{{code}}}}}
            """;
        var end = Full(47, cleared ? 0 : last);
        string supplement = scenario.EndsWith("-path", StringComparison.Ordinal)
            ? $$$"""{"print":{"msg":1,"task_id":71,"gcode_file":"Metadata/plate_1.gcode","print_error":{{{first}}}}}"""
            : Cause(first);
        bool interleaved = scenario.Contains("interleaved", StringComparison.Ordinal);
        string[] prefix = scenario.Contains("-early", StringComparison.Ordinal) ? [EarlyPlate] : [];
        string[] frames = (scenario.Contains("sparse", StringComparison.Ordinal), interleaved) switch
        {
            (true, true) => [SparseStop, foreign, NumberUpdate, plate, PlateUpdate,
                supplement, plate, PlateUpdate, foreign, NumberUpdate, end],
            (true, false) => [SparseStop, supplement, end],
            (false, true) => [delta, foreign, NumberUpdate, plate, PlateUpdate, NumberUpdate, end],
            _ => [active, delta, foreign, plate, foreign, end]
        };
        var decision = await sample(47, [.. prefix, .. frames]);
        Assert.Equal("job-submit", decision.GetProperty("jobId").GetString());
        string result = fault ? "failed" : "terminated";
        Assert.Equal(cleared ? result : null, decision.GetProperty("result").GetString());
        Assert.Equal(cleared ? first : last, decision.GetProperty("errorCode").GetInt32());
        var confirm = await sample(62, [plate, foreign, Full(62, last)]);
        Assert.Equal("endedUnknown", confirm.GetProperty("result").GetString());
        var repeat = await sample(100, [Full(100, last)]);
        Assert.Equal("job-submit", repeat.GetProperty("jobId").GetString());
        Assert.Equal("endedUnknown", repeat.GetProperty("result").GetString());
        Assert.Equal(12, repeat.GetProperty("skippedObjectIds")[0].GetInt32());
    }

    [Fact]
    public async Task Shared_alerts_survive_reordering_partial_reports_and_reconnect_until_confirmed_clear()
    {
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        registry.Add("bench", "bambu", "lan", "127.0.0.1", serial, "testcode");
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), limit.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);

        async Task SampleAsync(string hms, int error = 9)
        {
            clock.Advance(60);
            hub.Poll(api.ProbeAsync, limit.Token);
            await broker.JobRequests.Reader.ReadAsync(limit.Token);
            await broker.ReportAsync($$$"""
                {"print":{"msg":0,"gcode_state":"IDLE","print_error":{{{error}}},"mc_print_error_code":9,"hms":{{{hms}}}}}
                """, limit.Token);
            await hub.DrainAsync().WaitAsync(limit.Token);
        }

        const string list = """[{"attr":1,"code":1},{"attr":2,"code":1}]""";
        await SampleAsync(list);
        var a = SubscribeAlerts(hub);
        var b = SubscribeAlerts(hub);
        var first = Next(a, "snapshot");
        Assert.Equal(first.GetRawText(), Next(b, "snapshot").GetRawText());
        var id = first[0].GetProperty("active")[0].GetProperty("alertId").GetGuid();
        Assert.NotEqual(first[1].GetProperty("active")[0].GetProperty("alertId").GetGuid(),
            first[2].GetProperty("active")[0].GetProperty("alertId").GetGuid());
        await SampleAsync("""[{"attr":2,"code":1},{"attr":1,"code":1}]""");
        Assert.False(a.Queue.Reader.TryPeek(out _));
        await SampleAsync("""[{"attr":2,"code":1},null]""", 50348044);
        var partial = Next(a, "update");
        Assert.Equal("partial", partial[0].GetProperty("coverage").GetString());
        Assert.False(partial[0].GetProperty("active")[0].GetProperty("confirmed").GetBoolean());
        Assert.Empty(partial[2].GetProperty("active").EnumerateArray());
        clock.Advance(5);
        hub.Poll((_, _) => Task.FromResult(ProbeResult.Failed(ProbeFailure.Transport)), limit.Token);
        await hub.DrainAsync().WaitAsync(limit.Token);
        Assert.True(a.Queue.Reader.TryRead(out var lost));
        Assert.Null(lost.Data!["alert"]);
        await SampleAsync("[]", 0);
        AssertCleared(a, id);
        await SampleAsync(list);
        Assert.NotEqual(id, Next(a, "update")[0].GetProperty("active")[0].GetProperty("alertId").GetGuid());
    }

    private static void AssertCleared(Subscriber a, Guid id)
    {
        var cleared = Next(a, "snapshot")[0].GetProperty("cleared")[0];
        Assert.Equal(id, cleared.GetProperty("alertId").GetGuid());
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("clearedAt").ValueKind);
        Assert.Equal(JsonValueKind.String, cleared.GetProperty("clearedObservedAt").ValueKind);
    }

    private static Subscriber SubscribeAlerts(StateHub hub)
    {
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "a", Topics: ["printer.alert"]));
        Assert.True(client.Queue.Reader.TryRead(out var ready));
        Assert.Equal("subscribed", ready.Type);
        return client;
    }

    private static JsonElement Next(Subscriber client, string type)
    {
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        Assert.Equal(type, frame.Type);
        return frame.Data!["alert"]!.Value.GetProperty("sources");
    }

    private CliApplication Build(BrokerPrinter broker, IMqttClient? mqtt = null)
    {
        var builder = CliApplication.CreateBuilder();
        const string key = BambuLanDriver.DriverKey;
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { key }));
        builder.Services.AddScoped(sp => new PrinterRegistry(home.FullName, null, sp.GetRequiredService<PrinterDrivers>()));
        builder.Services.AddScoped(sp => new BambuLanDriver(sp.GetRequiredService<CurrentPrinter>(),
            (host, id, credential, sections, token) => BambuLanReader.ReadObservationAsync(
                host, id, credential, broker.Port, [broker.Root], sections, token, mqttClient: mqtt)));
        builder.Services.AddKeyedScoped<IPrinterDriver>(key, (sp, _) => sp.GetRequiredService<BambuLanDriver>());
        builder.Services.AddKeyedScoped<IPrinterProbeDriver>(key, (sp, _) => sp.GetRequiredService<BambuLanDriver>());
        return PrinterApplication.Build(builder);
    }

    public void Dispose() => home.Delete(recursive: true);
}
