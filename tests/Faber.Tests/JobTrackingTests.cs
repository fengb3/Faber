using System.Globalization;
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
