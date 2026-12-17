using System.Buffers;
using System.Globalization;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;

namespace Faber.Tests;

public sealed class JobTrackingTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-tracking-");
    private readonly PrinterRegistry registry;
    private readonly RegisteredPrinter printer;
    private readonly JobMonitor monitor = new();
    private int tick;

    public JobTrackingTests()
    {
        registry = ManagedDrivers.Registry(home.FullName);
        printer = registry.Add("desk", "bambu", "lan", "127.0.0.1", "20P000000000001");
    }

    public void Dispose() => home.Delete(recursive: true);

    [Theory]
    [InlineData("same", 2)]
    [InlineData("other", 1)]
    public void Missing_fields_do_not_relax_identity_checks(string title, int plate)
    {
        var first = Sample(Status());
        Assert.NotNull(first.JobId);
        var gap = Sample(Status(name: null, plate: null));
        Assert.Equal(first.JobId, gap.JobId);
        Assert.Null(gap.Plate);
        Assert.Null(gap.JobName);
        var end = Sample(Status(name: title, plate: plate, end: "finish"));
        Assert.Null(end.JobId);
        Assert.Null(end.Result);
    }

    [Fact]
    public void Conflicting_pause_cannot_reuse_current_id_or_skips()
    {
        Sample(Status(skips: [3]));
        Assert.Null(Sample(Status(plate: 2, paused: true)).JobId);
        Assert.Null(registry.Get("desk").Association!.JobId);
        var end = Sample(Status(plate: 2, end: "finish"));
        Assert.Null(end.Result);
        Assert.Null(end.SkippedObjectIds);
    }

    [Theory]
    [InlineData("70", "finish", "completed")]
    [InlineData(null, "finish", "completed")]
    [InlineData("70", "fault", "failed")]
    [InlineData(null, "cancel", "terminated")]
    public void Interleaved_end_does_not_discard_current_print_or_pending_cause(string? other, string evidence, string result)
    {
        var first = Sample(Status());
        if (evidence != "finish") Assert.Null(Sample(Status(end: "stop")).Result);
        var foreign = Sample(Status(id: other, end: "stop"));
        Assert.Null(foreign.Result);
        Assert.Null(foreign.JobId);
        var end = Sample(Status(end: evidence));
        Assert.Equal(result, end.Result);
        Assert.Equal(first.JobId, end.JobId);
    }

    [Theory]
    [InlineData("cancel", "terminated")]
    [InlineData("fault", "endedUnknown")]
    public void A_cli_number_gap_revokes_old_proof_but_retains_contradictions(string fresh, string result)
    {
        var active = Sample(Status(skips: [12]));
        Assert.Equal("terminated", Sample(Status(end: "cancel")).Result);
        var cli = ManagedDrivers.Registry(home.FullName);
        Assert.Null(cli.Track(printer, Status(id: null, end: "fault"), At(++tick)));
        var cleared = Sample(Status(end: "stop"));
        Assert.Null(cleared.JobId);
        Assert.Null(cleared.Result);
        Assert.Null(cleared.SkippedObjectIds);
        var verified = Sample(Status(end: fresh));
        Assert.Equal(active.JobId, verified.JobId);
        Assert.Equal(result, verified.Result);
        Assert.Null(verified.SkippedObjectIds);
    }

    [Fact]
    public void Bare_replacement_seen_by_cli_invalidates_previous_monitor_candidate()
    {
        var original = Sample(Status(skips: [12]));
        var cli = ManagedDrivers.Registry(home.FullName);
        Assert.Null(cli.Track(printer, Status(id: "72", name: null), At(++tick)));
        var stale = Sample(Status(end: "finish"));
        Assert.Null(stale.JobId);
        Assert.Null(stale.Result);
        Assert.Null(stale.SkippedObjectIds);
        var current = Sample(Status("72"));
        Assert.NotNull(current.JobId);
        Assert.NotEqual(original.JobId, current.JobId, StringComparer.Ordinal);
        Assert.Null(Sample(Status()).JobId);
    }

    [Fact]
    public void Raw_paths_are_not_valid_project_keys()
    {
        var sample = Status();
        var bad = sample with { Job = sample.Job! with { Constraints = new("same", 1, "private/other.gcode", false, false) } };
        Assert.Throws<InvalidOperationException>(() => Sample(bad));
        Assert.Null(registry.Get("desk").Association);
    }

    [Fact]
    public void Latest_observation_is_shared_even_when_payload_is_unchanged()
    {
        var first = Sample(Status());
        tick = 9;
        Assert.True(first.SameValues(Sample(Status())));
        var cli = ManagedDrivers.Registry(home.FullName);
        Assert.Null(cli.Track(cli.Get("desk"), Status(id: "70"), At(5)));
        Assert.Equal(first.JobId, cli.Get("desk").Association!.JobId);
    }

    [Fact]
    public void Newer_cli_reprint_blocks_late_completion_from_an_older_probe()
    {
        Sample(Status());
        var cli = ManagedDrivers.Registry(home.FullName);
        var current = cli.Track(cli.Get("desk"), Status(id: "70"), At(5));
        Assert.NotNull(current);
        var late = Sample(Status(end: "finish"));
        Assert.Null(late.Result);
        Assert.Null(late.JobId);
        Assert.Equal(current, cli.Get("desk").Association!.JobId);
    }

    [Fact]
    public void Previous_active_report_cannot_reassign_a_lower_numbered_reprint()
    {
        var old = Sample(Status(skips: [3]));
        var current = Sample(Status(id: "20"));
        Assert.NotNull(current.JobId);
        Assert.NotEqual(old.JobId, current.JobId, StringComparer.Ordinal);
        Assert.Null(Sample(Status()).JobId);
        Assert.Equal(current.JobId, Sample(Status(id: "20")).JobId);
        Assert.Null(Sample(Status(id: "20", end: "finish")).SkippedObjectIds);
    }

    [Fact]
    public void Skip_gap_preserves_verified_list_only_for_this_job()
    {
        Sample(Status(skips: [3]));
        Assert.Null(Sample(Status(paused: true)).SkippedObjectIds);
        Assert.Equal([3], Sample(Status(skips: [], end: "finish")).SkippedObjectIds!);
        Sample(Status(id: "72"));
        Assert.Empty(Sample(Status(id: "72", skips: [], end: "finish")).SkippedObjectIds!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cli_idle_invalidates_the_previous_candidate_even_when_device_reuses_the_number(bool reprint)
    {
        var previous = Sample(Status(skips: [3]));
        var cli = ManagedDrivers.Registry(home.FullName);
        var idle = Status() with { Active = false, State = "IDLE", Job = new("idle", null, null, null, null) };
        Assert.Null(cli.Track(printer, idle, At(++tick)));
        if (reprint)
        {
            var next = cli.Track(printer, Status(), At(++tick));
            Assert.NotNull(next);
            Assert.NotEqual(previous.JobId, next, StringComparer.Ordinal);
        }

        var end = Sample(Status(end: "finish"));
        Assert.Null(end.Result);
        Assert.Null(end.JobId);
        Assert.Null(end.SkippedObjectIds);
    }

    [Fact]
    public void New_cli_print_after_registry_commit_prevents_publication_of_the_older_probe()
    {
        Sample(Status());
        var end = Status(end: "finish");
        var observation = new JobObservation(end, registry.Track(printer, end, At(++tick), monitor: true));
        Assert.False(observation.SupersededBy(registry.Get("desk").Association));
        var cli = ManagedDrivers.Registry(home.FullName);
        Assert.NotNull(cli.Track(printer, Status(id: "72"), At(++tick)));
        Assert.True(observation.SupersededBy(registry.Get("desk").Association));
    }

    [Theory]
    [InlineData("same", 2)]
    [InlineData("other", 1)]
    public void Conflict_does_not_readmit_displaced_print(string title, int plate)
    {
        Sample(Status());
        Sample(Status(id: "72"));
        Assert.Null(Sample(Status("72", title, plate)).JobId);
        var late = registry.Track(printer, Status(), At(++tick), monitor: true);
        Assert.Equal(JobDisposition.Rejected, late.Disposition);
        Assert.Null(late.JobId);
        Sample(Status() with { Active = false, State = "IDLE", Job = new("idle", null, null, null, null) });
        Assert.NotNull(Sample(Status()).JobId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Cli_change_invalidates_cached_job_for_both_subscribers(bool ended, bool idle)
    {
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var cli = ManagedDrivers.Registry(home.FullName);
        var subscribe = new Command("subscribe", "req", SubId: "screen", Topics: ["printer.job", "printer.progress", "printer.connection"]);
        Subscriber Subscribe()
        {
            var client = new Subscriber();
            hub.Apply(client, subscribe);
            Take(client, "subscribed");
            return client;
        }

        async Task PollAsync(PrintStatus status)
        {
            clock.Advance(3);
            hub.Poll((target, token) =>
            {
                var tracked = registry.Track(target, status, At(++tick), monitor: true, token);
                return Task.FromResult(new ProbeResult(new(DateTime.UnixEpoch.AddSeconds(tick), status.Active == true ? 47 : 100,
                    1, 34, 1), null, new(status, tracked)));
            }, CancellationToken.None);
            await hub.DrainAsync();
        }

        await PollAsync(Status(skips: [12]));
        var cached = Status(end: ended ? "finish" : null, skips: [12]);
        if (ended) await PollAsync(cached);
        var old = Subscribe();
        CheckCachedSnapshot(old, ended);
        cli.Track(printer, cached, At(++tick));
        Assert.Equal("online", hub.Connection(printer).State);
        Assert.False(old.Queue.Reader.TryPeek(out _));

        cli.Track(printer, idle ? Status() with { Active = false, State = "IDLE", Job = new("idle", null, null, null, null) }
            : Status(id: "72"), At(++tick));
        var next = Subscribe();
        var snapshot = Take(next, "snapshot").Data!;
        Assert.Null(snapshot["job"]);
        Assert.Null(snapshot["progress"]);
        Assert.Equal("online", snapshot["connection"]!.Value.GetProperty("state").GetString());
        var update = Take(old, "update").Data!;
        Assert.Equal(2, update.Count);
        Assert.Null(update["job"]);
        Assert.Null(update["progress"]);

        await PollAsync(Status(id: "72"));
        foreach (var client in new[] { old, next })
        {
            var fresh = Take(client, "snapshot").Data!["job"]!.Value;
            Assert.Equal("72", fresh.GetProperty("deviceTaskId").GetString());
            Assert.Null(fresh.GetProperty("result").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, fresh.GetProperty("skippedObjectIds").ValueKind);
        }
    }

    private static void CheckCachedSnapshot(Subscriber client, bool ended)
    {
        var before = Take(client, "snapshot").Data!;
        var job = before["job"]!.Value;
        Assert.Equal("71", job.GetProperty("deviceTaskId").GetString());
        Assert.Equal(12, job.GetProperty("skippedObjectIds")[0].GetInt32());
        Assert.Equal(ended ? "completed" : null, job.GetProperty("result").GetString());
        Assert.Equal(ended ? 100 : 47, before["progress"]!.Value.GetProperty("percent").GetInt32());
    }

    private static Frame Take(Subscriber subscriber, string type)
    {
        Assert.True(subscriber.Queue.Reader.TryRead(out var frame));
        Assert.Equal(type, frame.Type);
        return frame;
    }

    [Theory]
    [InlineData(50348034, 50348044, "failed")]
    [InlineData(50348044, 50348034, "terminated")]
    public void Cleared_stop_preserves_the_verified_cause_across_probes(int first, int opposite, string result)
    {
        string[] changes = [
            """" "gcode_file":"plate_1.gcode" """",
            """" "gcode_file":"/data/Metadata/plate_1.gcode" """",
            """" "gcode_file":"" """",
            """" "gcode_file":"   " """",
            """ "gcode_file":null """,
            """ "subtask_name":null """,
            """ "plate_idx":0 """,
        ];
        foreach (string change in changes)
        {
            Sample(Status() with { Active = false, State = "IDLE", Job = new("idle", null, null, null, null) });
            var start = Sample(Status());
            var stopped = Sample(Probe(Stop(first), $$"""{"msg":1,"task_id":71,"gcode_state":"FAILED","print_error":0,{{change}}}"""));
            Assert.Equal(start.JobId, stopped.JobId);
            Assert.Equal(result, stopped.Result);
            Assert.Equal(first, stopped.ErrorCode);
            Assert.Equal(result, Sample(Probe(Stop(0))).Result);
            Assert.Equal("endedUnknown", Sample(Probe(Stop(opposite))).Result);
            Assert.Equal("endedUnknown", Sample(Probe(Stop(opposite))).Result);
        }

        static string Stop(int code) => $$"""
            {"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{code}},"subtask_name":"same",
            "plate_idx":1,"print_type":"local","gcode_file":"Metadata/plate_1.gcode"}
            """;
    }

    [Theory]
    [InlineData(71, 2)]
    [InlineData(72, 1)]
    public void Continuity_standalone_foreign_end_delta_cannot_retire_a_candidate(int task, int plate)
    {
        var original = Sample(Status(skips: [12]));
        var rejected = Sample(Probe($$"""
            {"msg":1,"task_id":{{task}},"plate_idx":{{plate}},"subtask_name":"same","gcode_state":"FAILED","print_error":50348034}
            """));
        Assert.Null(rejected.JobId);
        Assert.Null(rejected.Result);
        Assert.Equal(original.JobId, registry.Get("desk").Association!.JobId);
        Assert.Equal(original.JobId, Sample(Status()).JobId);
        var end = Sample(Status(end: "finish"));
        Assert.Equal("completed", end.Result);
        Assert.Equal([12], end.SkippedObjectIds!);
    }

    [Fact]
    public void Continuity_idle_then_unverified_delta_must_not_reuse_project_fields()
    {
        var first = Sample(Status(skips: [12]));
        var partial = Sample(Probe(
            """{"msg":0,"task_id":71,"subtask_name":"same","plate_idx":1,"gcode_state":"RUNNING","mc_percent":90}""",
            """{"msg":1,"task_id":71,"gcode_state":"IDLE"}""",
            """{"msg":1,"task_id":71,"gcode_state":"RUNNING"}"""));
        Assert.Null(partial.JobId);
        Assert.Null(partial.JobName);
        Assert.Null(partial.Plate);
        Assert.Null(partial.SkippedObjectIds);
        Assert.Null(registry.Get("desk").Association!.JobId);
        var next = Sample(Status());
        Assert.NotNull(next.JobId);
        Assert.NotEqual(first.JobId, next.JobId, StringComparer.Ordinal);
        Assert.Null(Sample(Status(end: "finish")).SkippedObjectIds);
    }

    [Theory]
    [InlineData(71, 2)]
    [InlineData(72, 1)]
    public void Continuity_active_full_report_survives_isolated_late_end(int task, int plate)
    {
        var first = Sample(Status());
        var report = Probe(
            """{"msg":0,"task_id":71,"subtask_name":"same","plate_idx":1,"gcode_state":"RUNNING","mc_percent":47}""",
            $$"""{"msg":1,"task_id":{{task}},"plate_idx":{{plate}},"gcode_state":"FINISH","mc_percent":100}""");
        Assert.Equal(47, report.ProgressPercent);
        Assert.Equal(first.JobId, Sample(report).JobId);
        Assert.Equal("completed", Sample(Status(end: "finish")).Result);
    }

    [Fact]
    public void Cleared_stop_without_a_confirmed_cause_stays_unverified()
    {
        Sample(Status());
        var stop = Probe(
            """{"msg":0,"task_id":71,"gcode_state":"FAILED","subtask_name":"same","plate_idx":1,"print_error":0}""",
            """{"msg":1,"task_id":71,"gcode_state":"FAILED","plate_idx":0,"print_error":50348044}""");
        Assert.Equal("partialStop", stop.Job!.EndEvidence);
        Assert.Null(Sample(stop).Result);
        Assert.True(registry.Get("desk").Association!.Active);
    }

    [Fact]
    public void Continuity_active_plate_replacement_is_not_an_isolated_end()
    {
        Sample(Status(skips: [12]));
        var report = Probe(
            """{"msg":1,"task_id":71,"plate_idx":2,"subtask_name":"same","gcode_state":"RUNNING"}""",
            """{"msg":1,"task_id":71,"plate_idx":2,"gcode_state":"FAILED","print_error":50348034}""",
            """{"msg":0,"task_id":71,"plate_idx":1,"subtask_name":"same","gcode_state":"RUNNING"}""");
        Assert.True(report.Job!.Constraints!.Interrupted);
        Assert.Null(Sample(report).JobId);
        Assert.Null(registry.Get("desk").Association!.JobId);
        var end = Sample(Status(end: "finish"));
        Assert.Null(end.Result);
        Assert.Null(end.SkippedObjectIds);
    }

    private const string OtherTask = """{"msg":1,"task_id":72,"gcode_state":"FAILED","print_error":50348044}""";
    private const string OtherPlate = """{"msg":1,"task_id":71,"plate_idx":2,"gcode_state":"FINISH","s_obj":[13]}""";
    private const string OtherPath = """
        {"msg":1,"task_id":71,"gcode_file":"Metadata/plate_2.gcode","gcode_state":"FAILED","print_error":50348034}
        """;

    [Theory]
    [InlineData(50348034, 50348044, null, "endedUnknown")]
    [InlineData(50348044, 50348034, null, "endedUnknown")]
    [InlineData(50348034, 0, "failed", "failed")]
    [InlineData(50348044, 0, "terminated", "terminated")]
    [InlineData(0, 50348034, "failed", "failed")]
    [InlineData(0, 50348044, "terminated", "terminated")]
    public void Interleaved_foreign_ends_neither_erase_nor_contribute_reasons(int first, int last, string? initial, string result)
    {
        string[][] insertions = [[], [OtherTask], [OtherPlate], [OtherPath], [OtherTask, OtherPlate, OtherPath, OtherTask]];
        foreach (var late in insertions)
        {
            foreach (string member in new[] { "", ""","plate_idx":1 """, ""","gcode_file":"plate_1.gcode" """ })
            {
                string delta = $$"""{"msg":1,"task_id":71,"gcode_state":"FAILED","print_error":{{first}}{{member}}}""";
                string complete = $$"""
                    {"msg":0,"task_id":71,"plate_idx":1,"subtask_name":"same","gcode_file":"Metadata/plate_1.gcode",
                    "gcode_state":"FAILED","print_error":{{last}}}
                    """;
                CheckSequence([delta, .. late, complete], initial, result);
                CheckSequence([.. late, delta, complete], initial, result);
                CheckSequence([delta, complete, .. late], initial, result);
            }
        }
    }

    private const string SparseStop = """{"msg":1,"task_id":71,"gcode_state":"FAILED","print_error":0}""";

    [Theory]
    [InlineData(50348034, 50348044, null, "endedUnknown")]
    [InlineData(50348044, 50348034, null, "endedUnknown")]
    [InlineData(50348034, 0, "failed", "failed")]
    [InlineData(50348044, 0, "terminated", "terminated")]
    public void Supplemental_reason_waits_for_full_or_registered_plate(int code, int last, string? initial, string result)
    {
        const string foreign = """{"msg":1,"task_id":71,"plate_idx":2,"print_error":50348034}""";
        const string reset = """{"msg":1,"task_id":71,"plate_idx":1,"print_error":0}""";
        foreach (string identity in new[] { """ "plate_idx":1""", """ "gcode_file":"Metadata/plate_1.gcode" """ })
        {
            string reason = $$"""{"msg":1,"task_id":71,{{identity}},"print_error":{{code}}}""";
            string full = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","plate_idx":1,"print_error":{{last}}}""";
            string sparse = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{last}}}""";
            CheckSequence([SparseStop, reason, full], initial, result);
            CheckSequence([SparseStop, foreign, reason, reset, foreign, full], initial, result);
            CheckSequence([SparseStop, reason, OtherTask, OtherPlate, reset, reason, sparse], initial, result);
        }
    }

    [Theory]
    [InlineData(50348034, 50348044, "terminated")]
    [InlineData(50348044, 50348034, "failed")]
    public void Other_plate_supplement_never_supplies_the_registered_reason(int foreign, int current, string result)
    {
        string reason = $$"""{"msg":1,"task_id":71,"plate_idx":2,"print_error":{{foreign}}}""";
        string full = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","plate_idx":1,"print_error":{{current}}}""";
        string sparse = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{current}}}""";
        CheckSequence([SparseStop, reason, full], result, result);
        CheckSequence([SparseStop, reason, sparse], result, result);
    }

    [Theory]
    [InlineData(50348034, "cancel")]
    [InlineData(50348044, "fault")]
    public void Supplemental_reason_across_probes_can_only_veto_the_matching_plate(int code, string opposite)
    {
        var start = Sample(Status(skips: [12]));
        var partial = Sample(Probe(SparseStop, $$"""{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{code}}}"""));
        Assert.Null(partial.Result);
        Assert.True(registry.Get("desk").Association!.Active);
        var first = Sample(Status(end: opposite));
        Assert.Equal(start.JobId, first.JobId);
        Assert.Null(first.Result);
        Assert.Equal("endedUnknown", Sample(Status(end: opposite)).Result);
    }

    [Theory]
    [InlineData(50348034, 0)]
    [InlineData(50348044, 0)]
    [InlineData(50348034, 50348044)]
    [InlineData(50348044, 50348034)]
    public void Number_gap_after_scoped_reason_invalidates_confirmation_but_not_counterevidence(int first, int last)
    {
        var start = Sample(Status(skips: [12]));
        var end = Sample(Probe(SparseStop,
            $$"""{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{first}}}""",
            """{"msg":1,"task_id":null,"gcode_state":"FAILED"}""",
            $$"""{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{last}}}"""));
        Assert.Equal(start.JobId, end.JobId);
        Assert.Null(end.SkippedObjectIds);
        Assert.Null(end.Result);
        Assert.Equal("endedUnknown", Sample(Status(end: "stop")).Result);
    }

    private const string EarlyPlate = """{"msg":1,"task_id":71,"plate_idx":2,"bed_temper":29}""";
    private const string EarlyPath = """{"msg":1,"task_id":71,"gcode_file":"Metadata/plate_2.gcode","bed_temper":29}""";

    [Theory]
    [InlineData(1, 50348034, 50348044, null, "endedUnknown")]
    [InlineData(1, 50348044, 50348034, null, "endedUnknown")]
    [InlineData(1, 50348034, 0, "failed", "failed")]
    [InlineData(1, 50348044, 0, "terminated", "terminated")]
    [InlineData(2, 50348034, 50348044, "terminated", "terminated")]
    [InlineData(2, 50348044, 50348034, "failed", "failed")]
    public void Moving_telemetry_cannot_choose_the_plate_of_a_sparse_stop(
        int plate, int code, int last, string? initial, string result)
    {
        string cause = $$"""{"msg":1,"task_id":71,"plate_idx":{{plate}},"print_error":{{code}}}""";
        string[] ends =
        [
            $$"""{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{last}}}""",
            $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{last}}}"""
        ];
        foreach (var end in ends)
        {
            CheckSequence([SparseStop, cause, end], initial, result);
            foreach (var reading in new[] { EarlyPlate, EarlyPath, PlateProgress, NumberTemperature })
            {
                CheckSequence([reading, SparseStop, cause, end], initial, result);
                CheckSequence([SparseStop, reading, cause, end], initial, result);
                CheckSequence([SparseStop, cause, reading, end], initial, result);
                CheckSequence([SparseStop, cause, end, reading], initial, result);
                CheckSequence([reading, SparseStop, OtherTask, reading, OtherPlate, cause, reading, end], initial, result);
            }
        }
    }

    [Theory]
    [InlineData(EarlyPath)]
    [InlineData(EarlyPlate)]
    public void A_plate_seen_only_on_telemetry_is_not_a_registered_constraint(string reading)
    {
        const string active = """{"msg":1,"task_id":71,"gcode_state":"RUNNING"}""";
        foreach (var sequence in new[] { new[] { reading }, [reading, active], [active, reading] })
        {
            var status = Probe(sequence);
            Assert.Equal(29, status.BedCelsius);
            Assert.Null(status.Job!.Plate);
            Assert.Null(status.Job.Constraints!.Plate);
            Assert.Null(status.Job.Constraints.ProjectKey);
        }
    }

    [Theory]
    [InlineData(EarlyPath)]
    [InlineData(EarlyPlate)]
    public void Early_telemetry_does_not_override_a_later_confirmed_active_plate(string reading)
    {
        var start = Sample(Status(skips: [12]));
        var end = Sample(Probe(reading,
            """{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"RUNNING"}""",
            SparseStop, """{"msg":1,"task_id":71,"plate_idx":2,"print_error":50348034}""",
            """{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":50348044}"""));
        Assert.Equal(start.JobId, end.JobId);
        Assert.Equal("terminated", end.Result);
        Assert.Equal([12], end.SkippedObjectIds!);
    }

    [Theory]
    [InlineData(1, 50348034, 50348044, null, "endedUnknown")]
    [InlineData(1, 50348044, 50348034, null, "endedUnknown")]
    [InlineData(1, 50348034, 0, "failed", "failed")]
    [InlineData(1, 50348044, 0, "terminated", "terminated")]
    [InlineData(2, 50348034, 50348044, "terminated", "terminated")]
    [InlineData(2, 50348044, 50348034, "failed", "failed")]
    public void Sparse_full_stop_before_supplement_still_needs_plate_confirmation(
        int plate, int code, int last, string? initial, string result)
    {
        string cause = $$"""{"msg":1,"task_id":71,"plate_idx":{{plate}},"print_error":{{code}}}""";
        string end = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{last}}}""";
        CheckSequence([EarlyPath, end, EarlyPlate, cause, PlateProgress], initial, result);
        CheckSequence([end, cause, EarlyPath], initial, result);
    }

    [Theory]
    [InlineData(50348034, 50348044, null, "endedUnknown")]
    [InlineData(50348044, 50348034, null, "endedUnknown")]
    [InlineData(50348034, 0, "failed", "failed")]
    [InlineData(50348044, 0, "terminated", "terminated")]
    public void A_sparse_active_baseline_cannot_authorize_an_arbitrary_plate(
        int first, int last, string? initial, string result)
    {
        const string active = """{"msg":0,"task_id":71,"gcode_state":"RUNNING","subtask_name":"same"}""";
        string cause = $$"""{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{first}}}""";
        string end = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{last}}}""";
        CheckSequence([active, EarlyPlate, SparseStop, cause, end], initial, result);
        CheckSequence([EarlyPlate, active, SparseStop, cause, EarlyPlate, end], initial, result);
    }

    [Theory]
    [InlineData("""{"msg":1,"task_id":72,"gcode_state":"RUNNING"}""")]
    [InlineData("""{"msg":1,"task_id":0,"gcode_state":"IDLE"}""")]
    public void Moving_telemetry_cannot_hide_a_boundary_after_a_sparse_stop(string boundary)
    {
        const string cause = """{"msg":1,"task_id":71,"plate_idx":1,"print_error":50348034}""";
        const string end = """{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":50348044}""";
        string[] frames = [SparseStop, cause, boundary, end];
        for (int i = 0; i <= frames.Length; i++)
        {
            Sample(Probe("""{"msg":0,"gcode_state":"IDLE","task_id":0}"""));
            Sample(Status(skips: [12]));
            var report = Sample(Probe([.. frames[..i], EarlyPlate, EarlyPath, .. frames[i..]]));
            Assert.Null(report.JobId);
            Assert.Null(report.Result);
            Assert.Null(report.SkippedObjectIds);
            Assert.Null(Sample(Status(end: "cancel")).Result);
        }
    }

    private void CheckSequence(string[] input, string? initial, string result)
    {
        Sample(Probe("""{"msg":0,"gcode_state":"IDLE","task_id":0}"""));
        var start = Sample(Status(skips: [12]));
        var decision = Sample(Probe(input));
        Assert.Equal(start.JobId, decision.JobId);
        Assert.Equal(initial, decision.Result);
        Assert.Equal([12], decision.SkippedObjectIds!);
        var repeat = Sample(Status(end: "stop"));
        Assert.Equal(start.JobId, repeat.JobId);
        Assert.Equal(result, repeat.Result);
        Assert.Equal([12], repeat.SkippedObjectIds!);
    }

    [Theory]
    [InlineData(50348034, "cancel")]
    [InlineData(50348044, "fault")]
    public void Interleaved_partial_stop_can_contradict_but_not_prove_a_later_end(int code, string opposite)
    {
        var start = Sample(Status(skips: [12]));
        var partial = Sample(Probe($$"""{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{code}}}""", OtherTask));
        Assert.Null(partial.Result);
        Assert.True(registry.Get("desk").Association!.Active);
        Assert.Null(Sample(Probe(OtherPlate)).Result);
        var first = Sample(Status(end: opposite));
        Assert.Equal(start.JobId, first.JobId);
        Assert.Null(first.Result);
        Assert.Equal("endedUnknown", Sample(Status(end: opposite)).Result);
    }

    [Theory]
    [InlineData("""{"msg":1,"task_id":72,"gcode_state":"RUNNING"}""")]
    [InlineData("""{"msg":1,"task_id":71,"plate_idx":2,"gcode_state":"RUNNING"}""")]
    [InlineData("""{"msg":1,"task_id":71,"gcode_file":"private/other.gcode"}""")]
    [InlineData("""{"msg":1,"task_id":0,"gcode_state":"IDLE"}""")]
    public void Interleaved_real_boundary_cannot_restore_an_old_candidate(string boundary)
    {
        Sample(Status(skips: [12]));
        var status = Probe(
            """{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"RUNNING","gcode_file":"plate_1.gcode"}""",
            """{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":50348034}""",
            OtherTask, NumberTemperature, boundary, OtherPlate, PlateTemperature,
            """{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","gcode_file":"plate_1.gcode","print_error":50348044}""");
        var end = Sample(status);
        Assert.Null(end.JobId);
        Assert.Null(end.SkippedObjectIds);
        Assert.Null(end.Result);
        Assert.Null(Sample(Status(end: "cancel")).Result);
    }

    [Theory]
    [InlineData(50348034, 0, "failed")]
    [InlineData(50348044, 0, "terminated")]
    [InlineData(50348034, 50348044, null)]
    [InlineData(50348044, 50348034, null)]
    public void Interleaved_sparse_full_report_uses_registered_plate(int first, int last, string? expected)
    {
        var active = Sample(Status(skips: [12]));
        var end = Sample(Probe(OtherPlate, OtherTask,
            $$"""{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{first}}}""",
            OtherPath, $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{last}}}"""));
        Assert.Equal(active.JobId, end.JobId);
        Assert.Equal(expected, end.Result);
        Assert.Equal(last == 0 ? first : last, end.ErrorCode);
        Assert.Equal(expected ?? "endedUnknown", Sample(Status(end: "stop")).Result);
    }

    [Theory]
    [InlineData("subtask_name", "other")]
    [InlineData("gcode_file", "other/plate_1.gcode")]
    public void Interleaved_sparse_end_cannot_hide_a_matching_plate_identity_conflict(string field, string value)
    {
        Sample(Probe("""
            {"msg":0,"task_id":71,"subtask_name":"same","plate_idx":1,"gcode_state":"RUNNING",
            "gcode_file":"plate_1.gcode","print_type":"local","s_obj":[12]}
            """));
        var reading = Sample(Probe(
            $$"""{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","{{field}}":"{{value}}","print_error":50348034}""",
            OtherTask, OtherPlate, """{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":50348044}"""));
        Assert.Null(reading.JobId);
        Assert.Null(reading.Result);
        Assert.Null(reading.SkippedObjectIds);
        Assert.Null(Sample(Status(end: "cancel")).JobId);
    }

    [Theory]
    [InlineData(50348034, 50348044, "terminated")]
    [InlineData(50348044, 50348034, "failed")]
    public void Interleaved_unscoped_conflict_is_resolved_only_with_a_verified_plate(int first, int last, string result)
    {
        var start = Sample(Status());
        string end = $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{last}}}""";
        foreach (int plate in new[] { 2, 1 })
        {
            var status = Probe(
                $$"""{"msg":1,"task_id":71,"plate_idx":{{plate}},"gcode_state":"FAILED","print_error":{{first}}}""",
                OtherTask, end);
            Assert.Equal("conflict", status.Job!.EndEvidence);
            var decision = Sample(status);
            Assert.Equal(start.JobId, decision.JobId);
            Assert.Equal(plate == 2 ? result : "endedUnknown", decision.Result);
        }
    }

    [Theory]
    [InlineData(50348034, 50348044)]
    [InlineData(50348044, 50348034)]
    public void Interleaved_missing_number_preserves_counterevidence_only(int first, int last)
    {
        var start = Sample(Status(skips: [12]));
        var end = Sample(Probe(
            $$"""{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{first}}}""",
            OtherPlate, OtherTask, """{"msg":1,"task_id":null,"gcode_state":"FAILED"}""",
            $$"""{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{last}}}"""));
        Assert.Equal(start.JobId, end.JobId);
        Assert.Null(end.SkippedObjectIds);
        Assert.Null(end.Result);
        Assert.Equal("endedUnknown", Sample(Status(end: "stop")).Result);
    }

    [Fact]
    public void Interleaved_temperature_does_not_select_the_last_unverified_end()
    {
        var start = Sample(Status());
        var end = Sample(Probe(
            """{"msg":1,"task_id":71,"gcode_state":"FAILED","print_error":50348034}""",
            OtherTask, """{"msg":1,"bed_temper":29}""", OtherPlate,
            """{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":50348044}"""));
        Assert.Equal(start.JobId, end.JobId);
        Assert.Null(end.Result);
        Assert.Equal("endedUnknown", Sample(Status(end: "cancel")).Result);
    }

    private const string NumberTemperature = """{"msg":1,"task_id":72,"bed_temper":29}""";
    private const string PlateTemperature = """{"msg":1,"plate_idx":2,"bed_temper":29}""";
    private const string PlateProgress = """{"msg":1,"task_id":71,"plate_idx":2,"mc_percent":99,"s_obj":[8]}""";
    private const string BareTemperature = """{"msg":1,"bed_temper":29}""";

    [Theory]
    [InlineData(50348034, 50348044, null, "endedUnknown")]
    [InlineData(50348044, 50348034, null, "endedUnknown")]
    [InlineData(50348034, 0, "failed", "failed")]
    [InlineData(50348044, 0, "terminated", "terminated")]
    public void Supplemental_deltas_do_not_select_a_terminal_candidate(int first, int last, string? initial, string result)
    {
        string[][] sequences =
        [
            [],
            [OtherTask, NumberTemperature],
            [NumberTemperature, OtherTask, NumberTemperature],
            ["""{"msg":1,"task_id":72,"subtask_name":"same"}""", OtherTask, NumberTemperature],
            ["""{"msg":1,"task_id":71,"plate_idx":2,"subtask_name":"same"}""", OtherPlate, PlateTemperature],
            [PlateProgress, OtherPlate, PlateTemperature],
            [OtherPlate, PlateProgress, OtherTask, NumberTemperature, PlateTemperature],
            [OtherTask, BareTemperature, """{"msg":1,"plate_idx":1,"print_error":0}"""],
            [OtherPlate, PlateTemperature],
            [OtherTask, """{"msg":1,"task_id":72,"plate_idx":1,"print_error":0}"""],
            [OtherPlate, """{"msg":1,"task_id":71,"plate_idx":2,"subtask_name":"same"}"""],
            [OtherTask, OtherPlate, PlateProgress, NumberTemperature, PlateProgress, BareTemperature],
            [OtherTask, NumberTemperature, """{"msg":1,"task_id":71,"print_error":0}""", NumberTemperature],
            [OtherPath, """{"msg":1,"task_id":71,"plate_idx":null,"gcode_state":null,"mc_percent":99}"""],
            [OtherTask, """{"msg":1,"task_id":73,"mc_percent":99}""", OtherPlate, PlateTemperature]
        ];
        foreach (var sequence in sequences)
        {
            string start = $$"""{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":{{first}}}""";
            string end = $$"""{"msg":0,"task_id":71,"plate_idx":1,"subtask_name":"same","gcode_state":"FAILED","print_error":{{last}}}""";
            CheckSequence([start, .. sequence, end], initial, result);
            CheckSequence([.. sequence, start, end], initial, result);
            CheckSequence([start, end, .. sequence], initial, result);
        }
    }

    [Theory]
    [InlineData(50348034, "cancel")]
    [InlineData(50348044, "fault")]
    public void Supplemental_cause_belongs_to_the_addressed_candidate_across_probes(int first, string opposite)
    {
        var start = Sample(Status(skips: [12]));
        var partial = Sample(Probe(
            """{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":0}""",
            OtherTask, OtherPlate, NumberTemperature,
            $$"""{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{first}}}""",
            PlateProgress, NumberTemperature));
        Assert.Null(partial.Result);
        Assert.True(registry.Get("desk").Association!.Active);
        var end = Sample(Status(end: opposite));
        Assert.Equal(start.JobId, end.JobId);
        Assert.Null(end.Result);
        Assert.Equal("endedUnknown", Sample(Status(end: opposite)).Result);
    }

    [Theory]
    [InlineData(OtherTask, NumberTemperature)]
    [InlineData(OtherPlate, PlateTemperature)]
    public void Supplemental_cannot_overwrite_a_verified_cause_after_a_late_end(string late, string follow)
    {
        var start = Sample(Status(skips: [12]));
        var status = Probe(
            """{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":50348034}""",
            late, follow, """{"msg":1,"print_error":50348044}""");
        var end = Sample(status);
        Assert.Equal("failed", end.Result);
        Assert.Equal(start.JobId, end.JobId);
        Assert.Equal(50348034, end.ErrorCode);
        Assert.Equal("endedUnknown", Sample(Status(end: "cancel")).Result);
    }

    [Theory]
    [InlineData(OtherTask, NumberTemperature)]
    [InlineData(OtherPlate, PlateTemperature)]
    public void Supplemental_cannot_consume_a_later_full_replacement(string late, string follow)
    {
        var start = Sample(Status(skips: [12]));
        var active = Sample(Probe(
            """{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"RUNNING"}""",
            late, follow, """{"msg":0,"task_id":72,"subtask_name":"new","plate_idx":2,"gcode_state":"RUNNING"}"""));
        Assert.NotNull(active.JobId);
        Assert.NotEqual(start.JobId, active.JobId, StringComparer.Ordinal);
        Assert.Equal("72", active.DeviceTaskId);
        Assert.Null(active.SkippedObjectIds);
        Assert.Null(active.Result);
        var end = Sample(Status("72", "new", 2, "finish"));
        Assert.Equal(active.JobId, end.JobId);
        Assert.Equal("completed", end.Result);
        Assert.Null(end.SkippedObjectIds);
    }

    [Fact]
    public void Supplemental_title_on_the_same_number_can_still_disprove_identity()
    {
        Sample(Status(skips: [12]));
        var end = Sample(Probe(
            """{"msg":1,"task_id":71,"subtask_name":"other","bed_temper":29}""",
            """{"msg":0,"task_id":71,"subtask_name":"same","plate_idx":1,"gcode_state":"FAILED","print_error":50348044}"""));
        Assert.Null(end.JobId);
        Assert.Null(end.Result);
        Assert.Null(end.SkippedObjectIds);
    }

    [Fact]
    public void Supplemental_progress_and_errors_cannot_escape_a_foreign_end()
    {
        var active = Sample(Status());
        var status = Probe(
            """
            {"msg":0,"task_id":71,"subtask_name":"same","gcode_state":"RUNNING","mc_percent":47,
            "gcode_file":"Metadata/plate_1.gcode","plate_idx":1,"print_type":"local","s_obj":[12]}
            """,
            OtherPlate, PlateProgress, OtherTask, NumberTemperature, PlateProgress,
            """{"msg":1,"task_id":72,"print_error":50348044}""");
        Assert.Equal(47, status.ProgressPercent);
        Assert.Equal(29, status.BedCelsius);
        var reading = Sample(status);
        Assert.Equal(active.JobId, reading.JobId);
        Assert.Equal("running", reading.Phase);
        Assert.Null(reading.ErrorCode);
        Assert.Equal([12], reading.SkippedObjectIds!);
        Assert.Equal("completed", Sample(Status(end: "finish")).Result);
    }

    private const string LateSamePlate = """{"msg":1,"task_id":72,"plate_idx":1,"gcode_state":"FAILED","print_error":0}""";

    private static string SparseFullStop(int code) =>
        $$"""{"msg":0,"task_id":71,"gcode_state":"FAILED","print_error":{{code}}}""";

    [Theory]
    [InlineData(0, 50348034, null)]
    [InlineData(0, 50348044, null)]
    [InlineData(50348034, 50348044, "failed")]
    [InlineData(50348044, 50348034, "terminated")]
    public void Unnumbered_reason_after_a_foreign_end_cannot_confirm_or_contradict_a_stop(
        int first, int lateCode, string? expected)
    {
        var end = SparseFullStop(first);
        string[][] insertions =
        [
            [LateSamePlate],
            [LateSamePlate, NumberTemperature, LateSamePlate],
            [OtherTask, BareTemperature],
        ];
        string[] updates =
        [
            $$"""{"msg":1,"plate_idx":1,"print_error":{{lateCode}}}""",
            $$"""{"msg":1,"gcode_file":"Metadata/plate_1.gcode","print_error":{{lateCode}}}""",
            $$"""{"msg":1,"print_error":{{lateCode}}}""",
            $$"""{"msg":1,"plate_idx":1,"gcode_state":"FAILED","print_error":{{lateCode}}}"""
        ];
        foreach (var late in insertions)
        {
            foreach (string update in updates)
            {
                var status = Probe([end, .. late, update]);
                Assert.Null(status.Job!.EndHints);
                Assert.Equal(first, status.Job.ErrorCode);
                CheckSequence([end, .. late, update, update], expected, expected ?? "endedUnknown");
            }
        }
    }

    [Theory]
    [InlineData(50348034, 50348044, "failed")]
    [InlineData(50348044, 50348034, "terminated")]
    public void Numbered_reason_or_unambiguous_delta_still_belongs_to_the_stop(int code, int opposite, string expected)
    {
        var stop = SparseFullStop(0);
        string own = $$"""{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{code}}}""";
        string implicitCause = $$"""{"msg":1,"plate_idx":1,"print_error":{{code}}}""";
        string other = $$"""{"msg":1,"task_id":72,"plate_idx":1,"print_error":{{opposite}}}""";
        string unrelated = $$"""{"msg":1,"plate_idx":2,"print_error":{{opposite}}}""";
        CheckSequence([stop, implicitCause, LateSamePlate], expected, expected);
        CheckSequence([LateSamePlate, stop, implicitCause], expected, expected);
        CheckSequence([stop, LateSamePlate, implicitCause, own, other], expected, expected);
        CheckSequence([stop, LateSamePlate, other, own, unrelated], expected, expected);
        CheckSequence([SparseFullStop(opposite), LateSamePlate, own], null, "endedUnknown");
        CheckSequence([stop, LateSamePlate, stop, implicitCause], expected, expected);
        CheckSequence([stop, unrelated, implicitCause], expected, expected);
        CheckSequence([SparseStop, implicitCause, stop], expected, expected);
    }

    [Theory]
    [InlineData(50348034)]
    [InlineData(50348044)]
    public void Unnumbered_supplement_cannot_use_plate_to_resolve_interleaved_late_reports(int code)
    {
        const string active = """{"msg":1,"task_id":71,"plate_idx":1,"gcode_state":"RUNNING"}""";
        const string full = """{"msg":0,"task_id":71,"plate_idx":1,"gcode_state":"FAILED","print_error":0}""";
        var follow = $$"""{"msg":1,"plate_idx":1,"print_error":{{code}},"bed_temper":29}""";
        Assert.Equal(29, Probe(full, LateSamePlate, follow).BedCelsius);
        CheckSequence([full, LateSamePlate, OtherPlate, follow], null, "endedUnknown");
        CheckSequence([full, OtherPlate, LateSamePlate, follow], null, "endedUnknown");
        CheckSequence([active, SparseStop, LateSamePlate, follow, full], null, "endedUnknown");
        CheckSequence([SparseStop, LateSamePlate, follow, full], null, "endedUnknown");
        CheckSequence([full, LateSamePlate, follow, full], null, "endedUnknown");
    }

    [Theory]
    [InlineData(0, 50348034, null)]
    [InlineData(0, 50348044, null)]
    [InlineData(50348034, 50348044, "failed")]
    [InlineData(50348044, 50348034, "terminated")]
    public async Task Foreign_end_follow_up_keeps_registry_and_both_subscribers_consistent(
        int first, int incoming, string? expected)
    {
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var command = new Command("subscribe", "req", SubId: "job", Topics: ["printer.job", "printer.progress"]);
        Subscriber Subscribe()
        {
            var client = new Subscriber();
            hub.Apply(client, command);
            Take(client, "subscribed");
            return client;
        }

        async Task PollAsync(PrintStatus status, int percent)
        {
            clock.Advance(3);
            hub.Poll((target, token) =>
            {
                var tracking = registry.Track(target, status, At(++tick), monitor: true, token);
                return Task.FromResult(new ProbeResult(new(DateTime.UnixEpoch.AddSeconds(tick), percent,
                    1, 34, 1), null, new(status, tracking)));
            }, CancellationToken.None);
            await hub.DrainAsync();
        }

        await PollAsync(Status(skips: [12]), 10);
        var existing = Subscribe();
        var previous = Take(existing, "snapshot").Data!["job"]!.Value;
        var id = previous.GetProperty("jobId").GetString();
        Assert.NotNull(id);
        var end = SparseFullStop(first);
        var follow = $$"""{"msg":1,"plate_idx":1,"print_error":{{incoming}}}""";
        foreach (int percent in new[] { 47, 50 })
        {
            await PollAsync(percent == 47 ? Probe(end, LateSamePlate, follow) : Probe(end), percent);
            var update = Take(existing, "update").Data!;
            var next = Subscribe();
            var snapshot = Take(next, "snapshot").Data!;
            hub.Disconnect(next);
            var job = snapshot["job"]!.Value;
            if (update.TryGetValue("job", out var changed)) previous = changed!.Value;
            Assert.Equal(percent, update["progress"]!.Value.GetProperty("percent").GetInt32());
            Assert.Equal(percent, snapshot["progress"]!.Value.GetProperty("percent").GetInt32());
            var association = registry.Get("desk").Association!;
            Assert.False(association.Active);
            Assert.Equal(id, association.JobId);
            Assert.Equal("71", association.DeviceId);
            foreach (var current in new[] { previous, job })
            {
                Assert.Equal(id, current.GetProperty("jobId").GetString());
                Assert.Equal(1, current.GetProperty("plate").GetInt32());
                Assert.Equal(12, current.GetProperty("skippedObjectIds")[0].GetInt32());
                Assert.Equal(first, current.GetProperty("errorCode").GetInt32());
                Assert.Equal(percent == 47 ? expected : expected ?? "endedUnknown", current.GetProperty("result").GetString());
            }
        }
    }

    [Theory]
    [InlineData(50348034, "failed")]
    [InlineData(50348044, "terminated")]
    public void Unnumbered_reason_cannot_inherit_a_number_across_discarded_foreign_telemetry(int code, string result)
    {
        var stop = SparseFullStop(0);
        string follow = $$"""{"msg":1,"plate_idx":1,"print_error":{{code}}}""";
        string own = $$"""{"msg":1,"task_id":71,"plate_idx":1,"print_error":{{code}}}""";
        const string other = """{"msg":1,"task_id":72,"plate_idx":1,"print_error":0}""";
        foreach (string late in new[] { NumberTemperature, other })
        {
            CheckSequence([stop, late, follow], null, "endedUnknown");
            CheckSequence([SparseStop, late, follow, stop], null, "endedUnknown");
            CheckSequence([stop, late, own], result, result);
            CheckSequence([stop, late, stop, follow], result, result);
        }
    }

    [Theory]
    [InlineData("""{"msg":1,"task_id":72,"gcode_state":"RUNNING"}""")]
    [InlineData("""{"msg":1,"task_id":0,"gcode_state":"IDLE"}""")]
    public void Unnumbered_reason_cannot_conceal_a_real_boundary(string boundary)
    {
        const string follow = """{"msg":1,"plate_idx":1,"print_error":50348044}""";
        var stop = SparseFullStop(0);
        Sample(Status(skips: [12]));
        var end = Sample(Probe(stop, LateSamePlate, follow, boundary, stop));
        Assert.Null(end.JobId);
        Assert.Null(end.SkippedObjectIds);
        Assert.Null(end.Result);
        Assert.Null(Sample(Probe(stop)).Result);
    }

    private static PrintStatus Probe(params string[] frames)
    {
        var reports = new BambuReports("20P000000000001") { IncludeJob = true };
        foreach (var frame in frames)
        {
            var bytes = Encoding.UTF8.GetBytes("{\"print\":" + frame + "}");
            Assert.True(reports.Merge(new ReadOnlySequence<byte>(bytes), DateTimeOffset.UnixEpoch));
        }
        return ObservationOutput.Summary(reports.ObserveProbe());
    }

    private JobReading Sample(PrintStatus status)
    {
        var decision = registry.Track(printer, status, At(++tick), monitor: true);
        return monitor.Observe(new(status, decision), DateTime.UnixEpoch.AddSeconds(tick));
    }

    private static string At(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds).ToString("O", CultureInfo.InvariantCulture);

    private static PrintStatus Status(string? id = "71", string? name = "same", int? plate = 1,
        string? end = null, bool paused = false, int[]? skips = null)
    {
        string state = paused ? "PAUSE" : "RUNNING";
        string phase = paused ? "paused" : "running";
        if (end is not null)
        {
            state = end == "finish" ? "FINISH" : "FAILED";
            phase = "ended";
        }
        return new(state, name, 10, 1, 10, null, null, null, id, end is null)
        {
            Job = new(phase, plate, skips, null, end)
        };
    }
}
