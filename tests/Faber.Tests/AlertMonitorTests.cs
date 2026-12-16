using Faber.Sdk;
using Faber.Serve;

namespace Faber.Tests;

public sealed class AlertMonitorTests
{
    [Fact]
    public void Delta_omission_preserves_time_and_same_probe_recurrence_allocates_new_identity()
    {
        var monitor = new AlertMonitor();
        var timestamp = DateTimeOffset.UnixEpoch;
        AlertReport report = new("hms", timestamp, true, [new(1, 2)]);
        AlertReading Sample(params AlertReport[] reports) => monitor.Observe(new(["hms"], reports), false);
        var first = Sample(report);
        var original = Assert.Single(first.Sources[0].Active);
        Assert.True(first.SameValues(Sample()));
        Assert.Equal(timestamp, Sample().Sources[0].ObservedAt);
        var clear = report with { Active = [], ObservedAt = timestamp.AddSeconds(1) };
        var next = Sample(clear, report with { ObservedAt = timestamp.AddSeconds(2) }).Sources[0];
        Assert.Equal(original.AlertId, Assert.Single(next.Cleared).AlertId);
        Assert.Equal(clear.ObservedAt, next.Cleared[0].ClearedObservedAt);
        Assert.NotEqual(original.AlertId, Assert.Single(next.Active).AlertId);
    }
}
