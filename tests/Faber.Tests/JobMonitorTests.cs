using System.Buffers;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;

namespace Faber.Tests;

public sealed class JobMonitorTests
{
    private readonly JobMonitor monitor = new();
    private DateTime time = DateTime.UnixEpoch;

    [Fact]
    public void Tracked_print_keeps_verified_skips_and_identity_until_idle_or_reprint()
    {
        Assert.Null(Read("FINISH").Result);
        Assert.Equal("preparing", Read("PREPARE").Phase);
        Assert.Empty(Read("RUNNING").SkippedObjectIds!);
        Assert.Equal("paused", Read("PAUSE", code: 0x03008001).Phase);
        Assert.Equal("running", Read("RUNNING", skips: "[3]").Phase);
        var end = Read("FINISH", skips: "null");
        Assert.Equal("completed", end.Result);
        Assert.Equal("job-a", end.JobId);
        Assert.Equal([3], end.SkippedObjectIds!);
        Assert.Null(end.EndedAt);
        Assert.True(end.SameValues(Read("FINISH")));
        var next = Read("RUNNING", id: "72", job: "job-b");
        Assert.Equal("job-b", next.JobId);
        Assert.Empty(next.SkippedObjectIds!);
        Assert.Null(next.Result);
        Assert.Null(Read("IDLE").DeviceTaskId);
        Assert.Null(Read("FINISH", id: "72").Result);
    }

    [Theory]
    [InlineData(0x0300400C, "terminated")]
    [InlineData(0x03004002, "failed")]
    [InlineData(0x0502C012, "endedUnknown")]
    [InlineData(42, "endedUnknown")]
    public void Stopped_print_requires_evidence_even_after_recheck(int code, string result)
    {
        Read("RUNNING");
        Assert.Null(Read("FAILED").Result);
        Assert.Equal("endedUnknown", Read("FAILED").Result);
        var end = Read("FAILED", code: code);
        Assert.Equal(result, end.Result);
        Assert.Equal(code, end.ErrorCode);
        Assert.Equal(result, Read("FAILED").Result);
    }

    [Fact]
    public void Conflict_or_missing_identity_cannot_confirm_success()
    {
        Read("RUNNING");
        Assert.Equal("terminated", Read("FAILED", code: 0x0300400C).Result);
        Assert.Equal("endedUnknown", Read("FINISH").Result);
        Assert.Null(Read("FINISH", id: "72").Result);
        Assert.Null(Read("RUNNING", id: "0").JobId);
        Assert.Null(Read("FINISH", id: "0").Result);
        Read("RUNNING");
        Assert.Null(Read("FINISH", plate: 2).Result);
        Read("RUNNING");
        Assert.Null(Read("FINISH", title: "other").Result);
    }

    [Theory]
    [InlineData("system", "[]")]
    [InlineData("local", "[2,2]")]
    [InlineData("local", "null")]
    public void Unverified_skip_list_is_not_an_empty_list(string type, string skips)
    {
        Assert.Null(Read("RUNNING", type: type, skips: skips).SkippedObjectIds);
    }

    [Fact]
    public void Delta_switch_cannot_attach_old_project_or_error_to_new_task()
    {
        var reports = new BambuReports { IncludeJob = true };
        Parse(reports, """{"msg":0,"printer_type":"N6","task_id":1,"gcode_state":"FAILED","subtask_name":"old","plate_idx":1,"gcode_file":"plate_1.gcode","print_type":"local","s_obj":[4],"print_error":50348044}""");
        var next = Parse(reports, """{"msg":1,"task_id":2,"gcode_state":"RUNNING"}""");
        Assert.Null(next.JobName);
        Assert.Null(next.Job!.SkippedObjectIds);
        Assert.Null(next.Job.ErrorCode);
        Assert.Null(next.Job.Plate);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("replace")]
    public async Task Reconnect_revalidates_task_and_device_without_changing_other_printers(string change)
    {
        var clock = new TestClock();
        var a = new RegisteredPrinter(Guid.NewGuid(), "a", "bambu", "lan", "localhost", "A");
        var b = a with { Id = Guid.NewGuid(), Name = "b", DeviceId = "B" };
        var hub = new StateHub(() => [a, b], clock);
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "mix", Topics: ["printer.job", "printer.progress"]));
        Assert.True(client.Queue.Reader.TryRead(out _));

        async Task PollAsync(bool lost, bool ended)
        {
            clock.Advance(2);
            hub.Poll((p, _) =>
            {
                if (lost && p.Id == a.Id) return Task.FromResult(ProbeResult.Failed(ProbeFailure.Transport));
                return Task.FromResult(Sample(p, ended, change));
            }, CancellationToken.None);
            await hub.DrainAsync();
        }

        await PollAsync(false, false);
        Assert.True(client.Queue.Reader.TryRead(out _));
        Assert.True(client.Queue.Reader.TryRead(out _));
        await PollAsync(true, false);
        Assert.True(client.Queue.Reader.TryRead(out var invalid));
        Assert.Equal(a.Id, invalid.PrinterId);
        Assert.Null(invalid.Data!["job"]);
        if (change == "replace") a = a with { DeviceId = "C", ConnectionRevision = Guid.NewGuid() };
        await PollAsync(false, true);
        for (int i = 0; i < 2; i++)
        {
            Assert.True(client.Queue.Reader.TryRead(out var frame));
            var job = frame.Data!["job"]!.Value;
            if (frame.PrinterId == a.Id)
            {
                Assert.Equal("snapshot", frame.Type);
                Assert.Null(job.GetProperty("jobId").GetString());
                Assert.Null(job.GetProperty("result").GetString());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, job.GetProperty("skippedObjectIds").ValueKind);
            }
            else
            {
                Assert.Equal("update", frame.Type);
                Assert.Single(frame.Data);
                Assert.Equal("job-b", job.GetProperty("jobId").GetString());
                Assert.Equal("completed", job.GetProperty("result").GetString());
                Assert.Equal(3, job.GetProperty("skippedObjectIds")[0].GetInt32());
            }
        }
        Assert.False(client.Queue.Reader.TryPeek(out _));
    }

    private ProbeResult Sample(RegisteredPrinter printer, bool ended, string change)
    {
        bool first = printer.Name == "a";
        string task = ended && first && change == "switch" ? "72" : "71";
        int skipped = first ? 2 : 3;
        var status = new PrintStatus(ended ? "FINISH" : "RUNNING", "same", 90, 1, 2, 0, null, null, task, !ended)
        {
            Job = new(ended ? "ended" : "running", 1, ended ? null : [skipped], null, ended ? "finish" : null)
        };
        return new(new(time, 90, 1, 2, 0), null, new(status, ended ? null : "job-" + printer.Name));
    }

    [Theory]
    [InlineData("70", "RUNNING")]
    [InlineData("71", null)]
    [InlineData("71", "IDLE")]
    public void Delta_cannot_borrow_an_unrelated_or_invalid_baseline(string id, string? state)
    {
        Read("RUNNING");
        var reports = new BambuReports { IncludeJob = true };
        Parse(reports, $$"""{"msg":0,"printer_type":"N6","task_id":"{{id}}","gcode_state":"{{state}}","print_error":0}""");
        var delta = Parse(reports, """{"msg":1,"task_id":71,"subtask_name":"same","gcode_state":"FINISH"}""");
        var reading = monitor.Observe(new(delta, null), time.AddSeconds(1));
        Assert.Null(reading.Result);
        Assert.Equal("unknown", reading.Phase);
    }

    [Fact]
    public void Partial_stop_cannot_be_overwritten_by_conflicting_full_success()
    {
        Read("RUNNING");
        var delta = Parse(new() { IncludeJob = true }, """{"msg":1,"printer_type":"N6","task_id":71,"gcode_state":"FAILED"}""");
        Assert.Null(monitor.Observe(new(delta, null), time.AddSeconds(1)).Result);
        Assert.Null(Read("FINISH").Result);
    }

    [Theory]
    [InlineData("""{"msg":1,"gcode_state":"FAILED","task_id":71}""", null, "endedUnknown")]
    [InlineData("""{"msg":1,"gcode_state":"FAILED","task_id":71,"print_error":50348044}""", null, "endedUnknown")]
    [InlineData("""{"msg":1,"gcode_state":"FAILED","task_id":72}""", "completed", "completed")]
    [InlineData("""{"msg":1,"gcode_state":"FAILED"}""", "completed", "completed")]
    [InlineData("""{"msg":1,"gcode_state":"FAILED","task_id":71,"plate_idx":2}""", "completed", "completed")]
    public async Task Single_probe_preserves_a_stop_only_for_the_same_print(
        string delta, string? firstResult, string recheckedResult)
    {
        Read("RUNNING");
        await using var broker = await BrokerPrinter.StartAsync("TEST123", "testcode");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", "TEST123", "testcode", broker.Port,
            [broker.Root], ["status"], limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync("{\"print\":" + delta + "}", limit.Token);
        await broker.ReportAsync("""
            {"print":{"command":"push_status","msg":0,"printer_type":"N6","task_id":71,"plate_idx":1,"gcode_state":"FINISH","print_error":0}}
            """, limit.Token);

        var status = ObservationOutput.Summary(await read);
        var end = monitor.Observe(new(status, null), time.AddSeconds(1));
        Assert.Equal("ended", end.Phase);
        Assert.Equal("job-a", end.JobId);
        Assert.Equal(0, end.ErrorCode);
        Assert.Equal(firstResult, end.Result);
        Assert.Equal(firstResult is null ? "conflict" : "finish", status.Job!.EndEvidence);
        Assert.Equal(recheckedResult, Read("FINISH").Result);
    }

    [Fact]
    public void Changed_plate_in_a_delta_cannot_keep_a_previous_job_even_during_pause()
    {
        Read("RUNNING");
        var reports = new BambuReports { IncludeJob = true };
        Parse(reports, """{"msg":0,"printer_type":"N6","task_id":71,"plate_idx":1,"gcode_state":"RUNNING"}""");
        var delta = Parse(reports, """{"msg":1,"task_id":71,"plate_idx":2,"gcode_state":"PAUSE"}""");
        Assert.Null(monitor.Observe(new(delta, "job-a"), time.AddSeconds(1)).JobId);
        Assert.Null(Read("FINISH", plate: 2).Result);
    }

    private JobReading Read(string state, string id = "71", string title = "same", string job = "job-a",
        int plate = 1, string skips = "[]", string type = "local", int code = 0)
    {
        var status = Parse(new() { IncludeJob = true }, $$"""
            {"msg":0,"printer_type":"N6","task_id":"{{id}}","subtask_name":"{{title}}","plate_idx":{{plate}},
             "gcode_file":"plate_{{plate}}.gcode","print_type":"{{type}}","s_obj":{{skips}},
             "gcode_state":"{{state}}","mc_percent":100,"print_error":{{code}}}
            """);
        time = time.AddSeconds(2);
        return monitor.Observe(new(status, status.Active == true ? job : null), time);
    }

    private static PrintStatus Parse(BambuReports reports, string print)
    {
        var bytes = Encoding.UTF8.GetBytes("{\"print\":" + print + "}");
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(bytes), DateTimeOffset.UnixEpoch));
        return ObservationOutput.Summary(reports.Observe(["status"]));
    }
}
