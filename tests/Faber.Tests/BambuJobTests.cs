using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuJobTests
{
    private const string Serial = "20P000000000000";
    private const string Frame = """
        {"print":{"msg":0,"command":"push_status","gcode_state":"RUNNING","task_id":"701","print_type":"local",
        "subtask_name":"pair","gcode_file":"Metadata/plate_2.gcode","plate_idx":2,"s_obj":[],"fun":"2000000000000",
        "device":{"nozzle":{"exist":1,"info":[{"id":0,"type":"HS01","diameter":0.4}]},
        "extruder":{"info":[{"id":1,"hnow":0,"info":8}]}},
        "ams":{"ams_exist_bits":"1","tray_exist_bits":"2","ams":[{"id":"0","tray":[{"id":"1","tray_type":"PETG","tray_color":"33AA44FF"}]}]}}}
        """;

    [Theory]
    [InlineData("""{"print":{"msg":1,"task_id":"702"}}""")]
    [InlineData("""{"print":{"msg":1,"task_id":null}}""")]
    [InlineData("""{"print":{"msg":1,"subtask_name":"other"}}""")]
    [InlineData("""{"print":{"msg":1,"plate_idx":1}}""")]
    [InlineData("""{"print":{"msg":1,"gcode_file":"another.gcode"}}""")]
    [InlineData("""{"print":{"msg":1,"print_type":"system"}}""")]
    public async Task JobSwitchRevokesProjectAndControlEvidenceUntilTheCurrentStateArrives(string change)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, "FAKECODE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var session = await OpenJobAsync(broker, Frame, token);
        Assert.Equal("701", session.Read(r => r.Project().TaskId));
        await broker.ReportAsync(change, token);
        // An ordered temperature delta marks delivery without supplying any job fields.
        await broker.ReportAsync("""{"print":{"msg":1,"bed_temper":45}}""", token);
        await ObserveAsync(session, r => r.Latest?.BedCelsius is not null, token);
        Assert.Null(session.Read(r => r.Latest?.State));
        foreach (var action in new[] { "pause", "terminate" })
            Assert.Throws<InvalidOperationException>(() => Check(action));
        Assert.Throws<InvalidOperationException>(() => session.Read(r => r.Project()));
        Assert.Null(session.Read(r => r.Skipped));
        await broker.ReportAsync("""{"print":{"msg":1,"gcode_state":"RUNNING"}}""", token);
        await ObserveAsync(session, r => r.Latest?.State == "RUNNING", token);
        Check("pause");
        Assert.Throws<InvalidOperationException>(() => session.Read(r => r.Project()));

        void Check(string action) => session.Read(r =>
        {
            r.CheckJob(action);
            return r.Latest;
        });
    }

    [Fact]
    public async Task JobSwitchCannotStartOnThePreviousFinish()
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, "FAKECODE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var session = await OpenJobAsync(broker, Finished, token);
        await broker.ReportAsync("""{"print":{"msg":1,"task_id":"702"}}""", token);
        await ObserveAsync(session, r => r.Latest?.DeviceTaskId == "702", token);
        var start = StartSameFileAsync(session, token);
        await Task.WhenAny(start, broker.SecondRequest.Task).WaitAsync(token);
        Assert.Equal(1, broker.RequestCount);
        Assert.Equal("notSent", (await start).Outcome);
    }

    [Theory]
    [InlineData("""{"print":{"msg":1,"task_id":"702","gcode_state":"RUNNING"}}""")]
    [InlineData("""{"print":{"msg":1,"task_id":"702","gcode_state":"RUNNING","plate_idx":1,"gcode_file":"plate_2.gcode","subtask_name":"pair.gcode"}}""")]
    [InlineData("""{"print":{"msg":0,"task_id":"702","gcode_state":"RUNNING","gcode_file":"pair [test]"}}""", true)]
    public async Task JobSwitchStartRequiresMatchingEvidenceForTheNewNumber(string ambiguous, bool package = false)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, "FAKECODE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var session = await OpenJobAsync(broker, Finished, token);
        var start = StartSameFileAsync(session, token, package);
        var sent = await broker.SecondRequest.Task.WaitAsync(token);
        using var json = JsonDocument.Parse(sent.Payload);
        var print = json.RootElement.GetProperty("print");
        string command = package ? "project_file" : "gcode_file";
        Assert.Equal(command, print.GetProperty("command").GetString());
        string? sequence = print.GetProperty("sequence_id").GetString();
        await broker.ReportAsync($$$"""{"print":{"command":"{{{command}}}","sequence_id":"{{{sequence}}}","result":"SUCCESS"}}""", token);
        await broker.ThirdRequest.Task.WaitAsync(token);
        await broker.ReportAsync(ambiguous, token);
        // A later verified job makes a premature confirmation observable without a timing assertion.
        await broker.ReportAsync("""{"print":{"msg":1,"task_id":"703","gcode_state":"PREPARE"}}""", token);
        await broker.ReportAsync(package ? """{"print":{"msg":1,"subtask_name":"pair [test]"}}"""
            : """{"print":{"msg":1,"gcode_file":"pair.gcode"}}""", token);
        var result = await start;
        Assert.Equal("accepted", result.Outcome);
        Assert.Equal("703", result.DeviceTaskId);
        Assert.Equal(3, broker.RequestCount);
    }

    private static string Finished => Frame.Replace("RUNNING", "FINISH", StringComparison.Ordinal)
        .Replace("pair", "pair.gcode", StringComparison.Ordinal);

    private static async Task<BambuJobSession> OpenJobAsync(BrokerPrinter broker, string report, CancellationToken token)
    {
        var opening = BambuJobSession.OpenAsync(("127.0.0.1", Serial, "FAKECODE"), broker.Port, [broker.Root], token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(report, token);
        return await opening;
    }

    private static async Task ObserveAsync(BambuJobSession session, Func<BambuReports, bool> received, CancellationToken token)
    {
        while (!session.Read(received))
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static Task<JobResult> StartSameFileAsync(BambuJobSession session, CancellationToken token, bool package = false)
    {
        var slice = new BambuSlice(2, [new(1, "PETG", "#33AA44")]) { Nozzles = [new(1, 0.4m, "Standard")] };
        string file = package ? "pair.gcode.3mf" : "pair.gcode";
        string title = package ? "pair [test]" : file;
        var request = new PrintRequest(new("usb", "test", file), 2, [new("1", "ams-0/slot-1")], false, []);
        return session.SendAsync(r => BambuJobs.StartCommand(r, request, slice, "/media/usb0/" + file, title, package), title, token);
    }

    [Fact]
    public void SkipUsesCurrentTaskPlateMaskAndNeverSkipsLastPart()
    {
        var reports = new BambuReports(Serial);
        Merge(reports, Frame);
        var identity = reports.Project();
        var plate = new CurrentPlate(2, [new(444, "left", false), new(480, "right", false)], null, null);
        var command = BambuJobs.SkipCommand(reports, identity, plate, 444);
        Assert.Equal("skip_objects", (string?)command["command"]);
        Assert.Equal(444, (int?)command["obj_list"]?[0]);
        Merge(reports, """{"print":{"msg":1,"s_obj":[444]}}""");
        Assert.Throws<InvalidOperationException>(() => BambuJobs.SkipCommand(reports, identity, plate, 444));
        Assert.Throws<InvalidOperationException>(() => BambuJobs.SkipCommand(reports, identity, plate, 480));
        Merge(reports, """{"print":{"msg":1,"task_id":"702","s_obj":[]}}""");
        Assert.Throws<InvalidOperationException>(() => BambuJobs.SkipCommand(reports, identity, plate, 444));
        Merge(reports, """{"print":{"msg":1,"print_type":"system"}}""");
        Assert.Throws<InvalidOperationException>(() => reports.Project());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartUsesVerifiedPathAndManualMapping(bool package)
    {
        var reports = new BambuReports(Serial);
        Merge(reports, Frame.Replace("RUNNING", "FAILED", StringComparison.Ordinal));
        var slice = new BambuSlice(2, [new(1, "PETG", "#33AA44")]) { Nozzles = [new(1, 0.4m, "Standard")] };
        string path = "/media/usb0/" + (package ? "bracket_1.gcode.3mf" : "bracket_1.gcode");
        var request = new PrintRequest(new("usb", "test", "original"), 2, [new("1", "ams-0/slot-1")], false, []);
        var cmd = BambuJobs.StartCommand(reports, request, slice, path, "submission", package);
        Assert.Equal(package ? "Metadata/plate_2.gcode" : path, (string?)cmd["param"]);
        Assert.Equal(package ? "file://" + path : null, (string?)cmd["url"]);
        Assert.Equal(1, (int?)cmd["ams_mapping"]?[0]);
        Assert.Equal(1, (int?)cmd["ams_mapping2"]?[0]?["slot_id"]);
        Merge(reports, """{"print":{"msg":1,"gcode_state":"RUNNING"}}""");
        Assert.Throws<InvalidOperationException>(() => BambuJobs.StartCommand(reports, request, slice, path, "submission", package));
    }

    [Theory]
    [InlineData("SUCCESS", "accepted")]
    [InlineData("FAIL", "rejected")]
    public async Task LoopbackPauseMatchesOnlyOwnReceiptAndReadsBack(string ack, string expected)
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, "FAKECODE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var opening = BambuJobSession.OpenAsync(("127.0.0.1", Serial, "FAKECODE"), broker.Port, [broker.Root], token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Frame, token);
        using var session = await opening;
        var send = session.SendAsync(reports =>
        {
            reports.CheckJob("pause");
            return new JsonObject { ["command"] = "pause" };
        }, null, token);
        var sent = await broker.SecondRequest.Task.WaitAsync(token);
        using var json = JsonDocument.Parse(sent.Payload);
        string? seq = json.RootElement.GetProperty("print").GetProperty("sequence_id").GetString();
        await broker.ReportAsync("""{"print":{"command":"pause","sequence_id":"0","result":"SUCCESS"}}""", token);
        await broker.ReportAsync($$$"""{"print":{"command":"pause","sequence_id":"{{{seq}}}","result":"{{{ack}}}","err_code":0}}""", token);
        if (expected == "accepted")
        {
            await broker.ThirdRequest.Task.WaitAsync(token);
            await broker.ReportAsync(Frame.Replace("RUNNING", "PAUSE", StringComparison.Ordinal), token);
        }
        var receipt = await send;
        Assert.Equal(expected, receipt.Outcome);
        if (expected == "accepted") Assert.True(receipt.Readback?.Matches);
        Assert.Equal(expected == "accepted" ? 3 : 2, broker.RequestCount);
    }

    [Fact]
    public void ResumeRequiresPausedStateAndFirmwarePermissionButNoTaskNumber()
    {
        var reports = new BambuReports(Serial);
        Merge(reports, """{"print":{"command":"push_status","msg":0,"gcode_state":"PAUSE","task_id":"0"}}""");
        reports.CheckJob("resume");
        reports.CheckJob("terminate");
        Merge(reports, """{"print":{"msg":1,"job_attr":32}}""");
        Assert.Throws<InvalidOperationException>(() => reports.CheckJob("resume"));
        Merge(reports, """{"print":{"msg":1,"gcode_state":"FINISH"}}""");
        Assert.Equal("没有正在打印的任务，操作不了", Assert.Throws<InvalidOperationException>(() => reports.CheckJob("terminate")).Message);
    }

    [Fact]
    public void X2DUsesModelLevelingOnlyWhenTheFullReportOmitsTheField()
    {
        var reports = new BambuReports(Serial);
        const string idle = """{"print":{"command":"push_status","msg":0,"gcode_state":"FINISH"}}""";
        Merge(reports, idle);
        var leveling = Assert.Single(reports.JobOptions()).Descriptor;
        Assert.Equal("bedLeveling", leveling.Name);
        Assert.True(leveling.Available);
        Assert.Equal(["true", "false", "auto"], leveling.Values!);
        Merge(reports, """{"print":{"msg":1,"gcode_state":"RUNNING"}}""");
        Assert.False(Assert.Single(reports.JobOptions()).Descriptor.Available);
        Merge(reports, """{"print":{"msg":1,"support_bed_leveling":1}}""");
        Assert.Equal(["true", "false"], Assert.Single(reports.JobOptions()).Descriptor.Values!);
        Merge(reports, """{"print":{"msg":1,"support_bed_leveling":0}}""");
        Merge(reports, """{"print":{"msg":1,"gcode_state":"FINISH"}}""");
        Assert.Empty(reports.JobOptions());
        Merge(reports, """{"print":{"msg":0,"gcode_state":"FINISH","support_bed_leveling":3}}""");
        Assert.Empty(reports.JobOptions());
        Merge(reports, idle);
        Assert.True(Assert.Single(reports.JobOptions()).Descriptor.Available);
    }

    [Fact]
    public void OptionsFollowReportedFirmwareMediaAndBusyState()
    {
        var reports = new BambuReports(Serial);
        Merge(reports, """{"print":{"command":"push_status","msg":0,"gcode_state":"IDLE","support_bed_leveling":2,"support_timelapse":true,"home_flag":0}}""");
        var choices = reports.JobOptions().ToDictionary(o => o.Descriptor.Name, o => o.Descriptor, StringComparer.Ordinal);
        Assert.Contains("auto", choices["bedLeveling"].Values!, StringComparer.Ordinal);
        Assert.False(choices["timelapse"].Available);
        Assert.NotNull(choices["timelapse"].Reason);
        Merge(reports, """{"print":{"msg":1,"home_flag":256,"support_bed_leveling":0}}""");
        Assert.True(Assert.Single(reports.JobOptions()).Descriptor.Available);
        Merge(reports, """{"print":{"msg":1,"home_flag":null}}""");
        Assert.False(Assert.Single(reports.JobOptions()).Descriptor.Available);
        Merge(reports, """{"print":{"msg":1,"home_flag":256,"gcode_state":"RUNNING"}}""");
        Assert.False(Assert.Single(reports.JobOptions()).Descriptor.Available);
    }

    [Fact]
    public async Task LostReceiptAfterDispatchStaysUnknownWithoutRetry()
    {
        await using var broker = await BrokerPrinter.StartAsync(Serial, "FAKECODE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var opening = BambuJobSession.OpenAsync(("127.0.0.1", Serial, "FAKECODE"), broker.Port, [broker.Root], token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Frame, token);
        using var session = await opening;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        var send = session.SendAsync(_ => new JsonObject { ["command"] = "stop" }, null, wait.Token);
        await broker.SecondRequest.Task.WaitAsync(token);
        await wait.CancelAsync();
        Assert.Equal("unknown", (await send).Outcome);
        Assert.Equal(2, broker.RequestCount);
    }

    [Fact]
    public void OnlyOfferOriginalPickImageWhenEveryNonBackgroundIdMatches()
    {
        // Two rows from top left: [444, background, 480], [background, 444, background].
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAE0lEQVR4nGPYw8gABA/AJAOEAwAd8wJcwqewJgAAAABJRU5ErkJggg==");
        Assert.True(BambuPickImage.Matches(png, [444, 480]));
        Assert.False(BambuPickImage.Matches(png, [444, 480, 481]));
        Assert.False(BambuPickImage.Matches(png, [444]));
        png[^1] ^= 1;
        Assert.False(BambuPickImage.Matches(png, [444, 480]));
    }

    private static void Merge(BambuReports reports, string data) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(data)), DateTimeOffset.UtcNow, strict: true));
}
