using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class JobControlAcceptanceTests
{
    private const string Serial = "20P000000000000";
    private const string Code = "FAKECODE";

    [Theory]
    [InlineData("702", null, false)]
    [InlineData(null, null, false)]
    [InlineData("702", """{"print":{"msg":1,"gcode_state":"PAUSE","bed_temper":45}}""", false)]
    [InlineData("702", """{"print":{"msg":1,"gcode_state":"PAUSE","job_attr":32,"bed_temper":45}}""", false)]
    [InlineData("702", """{"print":{"msg":1,"gcode_state":"PAUSE","job_attr":16,"bed_temper":45}}""", true)]
    [InlineData("701", """{"print":{"msg":1,"task_id":"701","bed_temper":45}}""", true)]
    [InlineData("701", """{"print":{"msg":1,"bed_temper":45}}""", true)]
    public async Task JobSwitchResumeUsesOnlyCurrentStateAndPermission(string? id, string? update, bool allowed)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var session = await OpenWithReportAsync(broker,
            """{"print":{"msg":0,"task_id":"701","gcode_state":"PAUSE","job_attr":16}}""", token);
        if (id != "701")
            await broker.ReportAsync($$$"""{"print":{"msg":1,"task_id":"{{{id ?? "0"}}}"}}""", token);
        if (update is not null) await broker.ReportAsync(update, token);
        // Broker injection is asynchronous. Observe the final delta under the dispatch lock.
        while (!session.Read(r => r.Latest?.DeviceTaskId == id && (update is null || r.Latest?.BedCelsius.Equals(45d) == true)))
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        var driver = new BambuJobs(new BambuStorage(new LoopbackPrinter(), 1, [broker.Root]), _ => Task.FromResult(session));
        var control = driver.ControlAsync("resume", token);
        if (allowed)
        {
            await AcceptControlAsync(broker, "resume", token);
            await broker.ReportAsync(Status("RUNNING", id!), token);
            var result = await control;
            Assert.Equal("accepted", result.Outcome);
            Assert.True(result.Readback?.Matches);
            Assert.Equal(3, broker.RequestCount);
            return;
        }

        if (await Task.WhenAny(control, broker.SecondRequest.Task).WaitAsync(token) != control)
        {
            using var json = JsonDocument.Parse((await broker.SecondRequest.Task).Payload);
            var print = json.RootElement.GetProperty("print");
            Assert.Equal("resume", print.GetProperty("command").GetString());
            string? sequence = print.GetProperty("sequence_id").GetString();
            await broker.ReportAsync($$$"""{"print":{"command":"resume","sequence_id":"{{{sequence}}}","result":"rejected"}}""", token);
        }
        Assert.Equal("notSent", (await control).Outcome);
        Assert.Equal(1, broker.RequestCount);
    }

    [Fact]
    public void LateReportCannotBorrowTheIdOfADifferentJobWithTheSameDeviceNumber()
    {
        var home = Directory.CreateTempSubdirectory("faber-job-order-");
        try
        {
            var registry = ManagedDrivers.Registry(home.FullName);
            var printer = registry.Add("home", "bambu", "lan", "127.0.0.1", Serial);
            var current = new PrintStatus("RUNNING", "current", 20, 2, 10, null, null, null, "701", true);
            var now = DateTimeOffset.UtcNow;
            string observed = now.ToString("O", CultureInfo.InvariantCulture);
            string earlier = now.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture);
            var job = registry.Track(printer, current, observed);
            Assert.NotNull(job);
            Assert.Equal(job, registry.Track(printer, current, earlier));
            Assert.Null(registry.Track(printer, current with { JobName = "previous" }, earlier));
            Assert.Equal(job, registry.Track(printer, current, observed));
        }
        finally { home.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("pause", "RUNNING", "pause", "PAUSE", "701", "701", true)]
    [InlineData("resume", "PAUSE", "resume", "RUNNING", "701", "701", true)]
    [InlineData("terminate", "RUNNING", "stop", "FAILED", "701", "701", true)]
    [InlineData("terminate", "PAUSE", "stop", "FAILED", "701", "701", true)]
    [InlineData("resume", "PAUSE", "resume", "RUNNING", "701", "702", null)]
    [InlineData("pause", "RUNNING", "pause", "PAUSE", "0", "701", null)]
    [InlineData("pause", "RUNNING", "pause", "PAUSE", "701", "701", null, "replacement")]
    public async Task ExternalControlSendsOnceAndChecksTheTaskAfterAcceptance(string action, string initial, string command,
        string final, string before, string after, bool? matches, string readbackName = "pair")
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync(action, token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync(Status(initial, before), token);
        await AcceptControlAsync(broker, command, token);
        await broker.ReportAsync(Status(final, after, readbackName), token);
        if (command == "stop")
            await broker.ReportAsync("""{"print":{"msg":1,"print_error":50348044}}""", token);

        var result = await control;
        Assert.Equal("accepted", result.Outcome);
        var observed = Assert.IsType<JobReadback>(result.Readback);
        Assert.Equal(final, observed.State);
        Assert.Equal(after, observed.DeviceTaskId);
        Assert.Equal(matches, observed.Matches);
        if (command == "stop") Assert.Equal(0x0300400C, observed.PrintError);
        Assert.Equal(3, broker.RequestCount);
    }

    [Fact]
    public async Task AcceptedSkipWithoutAFreshFullReportKeepsReadbackUnknownAndDoesNotResend()
    {
        const string active = """
            {"print":{"msg":0,"gcode_state":"RUNNING","task_id":"701","print_type":"local","plate_idx":1,
            "subtask_name":"pair","gcode_file":"Metadata/plate_1.gcode","s_obj":[],"fun":"2000000000000"}}
            """;
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using (var session = await OpenWithReportAsync(broker, active, token))
        {
            var plate = new CurrentPlate(1, [new(444, "left", false), new(480, "right", false)], null, null);
            var identity = session.Read(reports => reports.Project());
            var skip = session.SendAsync(reports => BambuJobs.SkipCommand(reports, identity, plate, 444), null, token);
            await AcceptControlAsync(broker, "skip_objects", token);
            // A delta alone cannot confirm which task was active after acceptance.
            await broker.ReportAsync("""{"print":{"msg":1,"s_obj":[444]}}""", token);
            var result = await skip;
            Assert.Equal("accepted", result.Outcome);
            Assert.Null(result.Readback);
            Assert.Equal(3, broker.RequestCount);
        }

        using var later = await OpenWithReportAsync(broker, active.Replace("[]", "[444]", StringComparison.Ordinal), token);
        Assert.Equal("701", later.Read(reports => reports.Project().TaskId));
        Assert.Equal([444], Assert.IsType<int[]>(later.Read(reports => reports.Skipped)));
        Assert.Equal(4, broker.RequestCount);
    }

    [Fact]
    public async Task AcceptedStopWithoutCancellationCodeKeepsUnmatchedReadbackAndDoesNotResend()
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync("terminate", token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync(Status("RUNNING", "701"), token);
        await AcceptControlAsync(broker, "stop", token);
        await broker.ReportAsync(Status("FAILED", "701"), token);

        var result = await control;
        Assert.Equal("accepted", result.Outcome);
        var observed = Assert.IsType<JobReadback>(result.Readback);
        Assert.Equal("701", observed.DeviceTaskId);
        Assert.Equal("FAILED", observed.State);
        Assert.Equal(0, observed.PrintError);
        Assert.False(observed.Matches);
        Assert.Contains("尚未确认", result.Message, StringComparison.Ordinal);
        Assert.Equal(3, broker.RequestCount);

        using var later = await OpenWithReportAsync(broker, Status("FAILED", "701", error: 50348044), token);
        Assert.Equal("701", later.Read(reports => reports.Latest?.DeviceTaskId));
        Assert.Equal("FAILED", later.Read(reports => reports.Latest?.State));
        Assert.Equal(0x0300400C, later.Read(reports => reports.JobError));
        Assert.Equal(4, broker.RequestCount);
    }

    [Fact]
    public async Task RejectedBareGcodePauseIsNotRetriedAndTheSameTaskStillReportsRunning()
    {
        static string Running(int error) => $$$"""
            {"print":{"msg":0,"gcode_state":"RUNNING","task_id":"5542","print_type":"system",
            "gcode_file":"Faber020ClearHex.gcode","total_layer_num":16,"print_error":{{{error}}}}}
            """;

        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync("pause", token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync(Running(0), token);
        var sent = await broker.JobRequests.Reader.ReadAsync(token);
        using var json = JsonDocument.Parse(sent.Payload);
        var print = json.RootElement.GetProperty("print");
        Assert.Equal("pause", print.GetProperty("command").GetString());
        string? sequence = print.GetProperty("sequence_id").GetString();
        // Synthetic rejection. The observed error code belongs to the subsequent status report.
        await broker.ReportAsync($$$"""{"print":{"command":"pause","sequence_id":"{{{sequence}}}","result":"rejected"}}""", token);

        var result = await control;
        Assert.Equal("rejected", result.Outcome);
        Assert.Null(result.Readback);
        Assert.Equal(2, broker.RequestCount);

        using var later = await OpenWithReportAsync(broker, Running(84066322), token);
        Assert.Equal("5542", later.Read(reports => reports.Latest?.DeviceTaskId));
        Assert.Equal("RUNNING", later.Read(reports => reports.Latest?.State));
        Assert.Equal(0x0502C012, later.Read(reports => reports.JobError));
        Assert.Equal(2, broker.ConnectCount);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("terminate", "FINISH")]
    [InlineData("resume", "FAILED")]
    [InlineData("resume", "RUNNING")]
    [InlineData("pause", "PAUSE")]
    [InlineData("pause", "UNKNOWN")]
    public async Task InvalidControlStopsAfterReadingTheCurrentStatus(string action, string state)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync(action, token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Status(state, "701"), token);
        var result = await control;
        Assert.Equal("notSent", result.Outcome);
        if (state is "FINISH" or "FAILED") Assert.Equal("没有正在打印的任务，操作不了", result.Message);
        Assert.Equal(1, broker.RequestCount);
    }

    [Fact]
    public void BareGcodeCannotReuseThePreviousProjectsPlateEvenWithMatchingTaskAndPlateIds()
    {
        var reports = new BambuReports(Serial);
        const string frame = """
            {"print":{"msg":0,"gcode_state":"RUNNING","task_id":"701","print_type":"local","plate_idx":2,
            "subtask_name":"pair","gcode_file":"pair.gcode","s_obj":[],"fun":"2000000000000"}}
            """;
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(frame)), DateTimeOffset.UtcNow, strict: true));
        Assert.Throws<InvalidOperationException>(() => reports.Project());
    }

    [Fact]
    public async Task AcceptedStopAllowsTheSameFailedPrintToSupplyItsCancellationCodeLate()
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync("terminate", token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync(Status("RUNNING", "701"), token);
        await AcceptControlAsync(broker, "stop", token);
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        await broker.ReportAsync(Status("FAILED", "701"), token);
        await Task.Delay(TimeSpan.FromSeconds(4), token);
        Assert.False(control.IsCompleted);
        await broker.ReportAsync("""{"print":{"msg":1,"print_error":50348044}}""", token);

        var result = await control;
        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(new JobReadback("FAILED", "701", null, 50348044, true), result.Readback);
        Assert.Contains("已读回", result.Message, StringComparison.Ordinal);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("""{"print":{"msg":1,"task_id":"702","subtask_name":"pair"}}""")]
    [InlineData("""{"print":{"msg":1,"plate_idx":2}}""")]
    [InlineData("""{"print":{"msg":1,"subtask_name":"another"}}""")]
    [InlineData("""{"print":{"msg":1,"gcode_state":"FINISH"}}""")]
    public async Task ControlMustRememberAnInterveningSwitchBeforeTheFirstCompleteReadback(string change)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync("terminate", token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"RUNNING","task_id":"701","subtask_name":"pair","plate_idx":1}}""", token);
        await AcceptControlAsync(broker, "stop", token);
        await broker.ReportAsync(change, token);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"FAILED","task_id":"701","subtask_name":"pair","plate_idx":1,"print_error":50348044}}""", token);
        var result = await control;
        Assert.Equal("accepted", result.Outcome);
        Assert.Null(Assert.IsType<JobReadback>(result.Readback).Matches);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("""{"msg":1,"plate_idx":2,"gcode_file":"Metadata/plate_2.gcode"}""", null)]
    [InlineData("""{"msg":1,"subtask_name":"another"}""", null)]
    [InlineData("""{"msg":1,"gcode_file":"Metadata/plate_2.gcode"}""", null)]
    [InlineData("""{"msg":1,"print_error":50348032}""", null)]
    [InlineData("""{"msg":1,"print_error":50348034}""", null)]
    [InlineData("""{"msg":1,"print_error":83902467}""", null)]
    [InlineData("""{"msg":1,"print_error":12345}""", true)]
    [InlineData("""{"msg":1,"plate_idx":1}""", true)]
    public async Task AcceptedStopRemembersConflictsAfterLearningMissingProjectFields(string delta, bool? expected)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync("terminate", token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"RUNNING","task_id":"701"}}""", token);
        await AcceptControlAsync(broker, "stop", token);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"FAILED","task_id":"701","subtask_name":"pair","plate_idx":1,"gcode_file":"Metadata/plate_1.gcode","print_error":0}}""", token);
        await broker.ReportAsync("{\"print\":" + delta + "}", token);
        await broker.ReportAsync("""{"print":{"msg":0,"gcode_state":"FAILED","task_id":"701","subtask_name":"pair","plate_idx":1,"gcode_file":"Metadata/plate_1.gcode","print_error":50348044}}""", token);

        var result = await control;
        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(expected, Assert.IsType<JobReadback>(result.Readback).Matches);
        Assert.Contains(expected == true ? "已读回" : "尚未确认", result.Message, StringComparison.Ordinal);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("0", "701", 1, 0)]
    [InlineData("701", "0", 1, 0)]
    [InlineData("0", "0", 1, 0)]
    [InlineData("701", "701", 2, 0)]
    [InlineData("701", "701", 1, 50348032)]
    public async Task StopCannotUseLateCodeAfterAmbiguousFirstReport(string initialId, string finalId, int filePlate, int error)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, Code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var control = Driver(broker).ControlAsync("terminate", token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync(Status("RUNNING", initialId), token);
        await AcceptControlAsync(broker, "stop", token);
        await broker.ReportAsync($$$"""
            {"print":{"msg":0,"gcode_state":"FAILED","task_id":"{{{finalId}}}","subtask_name":"pair","plate_idx":1,
            "gcode_file":"Metadata/plate_{{{filePlate}}}.gcode","print_error":{{{error}}}}}
            """, token);
        await broker.ReportAsync("""{"print":{"msg":1,"print_error":50348044}}""", token);
        var result = await control;
        Assert.Equal("accepted", result.Outcome);
        Assert.Null(Assert.IsType<JobReadback>(result.Readback).Matches);
        Assert.Contains("尚未确认", result.Message, StringComparison.Ordinal);
        Assert.Equal(3, broker.RequestCount);
    }

    [Fact]
    public void NewPrintDoesNotAdvertiseTheLastLayerAtZeroPercent()
    {
        var reports = new BambuReports(Serial) { IncludeJob = true };
        void Push(string json) => Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), DateTimeOffset.UtcNow));
        Push("""{"print":{"msg":0,"task_id":"701","gcode_state":"FINISH","subtask_name":"pair","mc_percent":100,"layer_num":34,"total_layer_num":34}}""");
        Assert.Equal(34, reports.Latest!.Layer);
        Push("""{"print":{"msg":0,"task_id":"702","gcode_state":"RUNNING","subtask_name":"pair","mc_percent":0,"layer_num":34,"total_layer_num":34}}""");
        Assert.Equal("702", reports.Latest.DeviceTaskId);
        Assert.Equal(0, reports.Latest.ProgressPercent);
        Assert.Equal(34, reports.Latest.TotalLayers);
        Assert.Null(reports.Latest.Layer);
        Push("""{"print":{"msg":1,"mc_percent":4}}""");
        Assert.Null(reports.Latest.Layer);
        Push("""{"print":{"msg":1,"layer_num":0}}""");
        Assert.Equal(0, reports.Latest.Layer);
        Push("""{"print":{"msg":1,"layer_num":1,"mc_percent":49}}""");
        Assert.Equal(1, reports.Latest.Layer);
    }

    [Theory]
    [InlineData("RUNNING", 0, 1, 1, 1)]
    [InlineData("RUNNING", 0, 1, 34, 1)]
    [InlineData("RUNNING", 99, 34, 34, 34)]
    [InlineData("FAILED", 0, 34, 34, 34)]
    [InlineData("PREPARE", 0, 34, 34, null)]
    public void OnlyContradictoryStartLayersAreHidden(string state, int percent, int layer, int total, int? expected)
    {
        var reports = new BambuReports(Serial) { IncludeJob = true };
        string json = $$$"""{"print":{"msg":0,"task_id":"701","gcode_state":"{{{state}}}","mc_percent":{{{percent}}},"layer_num":{{{layer}}},"total_layer_num":{{{total}}}}}""";
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), DateTimeOffset.UtcNow));
        Assert.Equal(expected, reports.Latest!.Layer);
    }

    private static string Status(string state, string id, string name = "pair", int error = 0) =>
        $$$"""{"print":{"msg":0,"gcode_state":"{{{state}}}","subtask_name":"{{{name}}}","task_id":"{{{id}}}","print_error":{{{error}}}}}""";

    private static async Task<BambuJobSession> OpenWithReportAsync(BrokerPrinter broker, string report, CancellationToken token)
    {
        var opening = BambuJobSession.OpenAsync(("127.0.0.1", Serial, Code), broker.Port, [broker.Root], token);
        await ExpectPushAllAsync(broker, token);
        await broker.ReportAsync(report, token);
        return await opening;
    }

    private static async Task AcceptControlAsync(BrokerPrinter broker, string command, CancellationToken token)
    {
        var sent = await broker.JobRequests.Reader.ReadAsync(token);
        using var json = JsonDocument.Parse(sent.Payload);
        var print = json.RootElement.GetProperty("print");
        Assert.Equal(command, print.GetProperty("command").GetString());
        Assert.False(print.TryGetProperty("task_id", out _));
        if (command == "skip_objects") Assert.Equal(444, Assert.Single(print.GetProperty("obj_list").EnumerateArray()).GetInt32());
        string? sequence = print.GetProperty("sequence_id").GetString();
        await broker.ReportAsync($$$"""{"print":{"command":"{{{command}}}","sequence_id":"{{{sequence}}}","result":"SUCCESS"}}""", token);
        await ExpectPushAllAsync(broker, token);
    }

    private static async Task ExpectPushAllAsync(BrokerPrinter broker, CancellationToken token)
    {
        var sent = await broker.JobRequests.Reader.ReadAsync(token);
        using var json = JsonDocument.Parse(sent.Payload);
        Assert.Equal("pushall", json.RootElement.GetProperty("pushing").GetProperty("command").GetString());
    }

    private static BambuJobs Driver(BrokerPrinter broker) =>
        new(new BambuStorage(new LoopbackPrinter(), 1, [broker.Root]),
            ct => BambuJobSession.OpenAsync(("127.0.0.1", Serial, Code), broker.Port, [broker.Root], ct));

    private sealed class LoopbackPrinter : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => new("home", new("127.0.0.1", Serial));
        public string ReadCredential(string expectedDriverKey) => Code;
    }
}
