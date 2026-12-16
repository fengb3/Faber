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
