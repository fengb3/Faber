using System.Globalization;
using Faber.Registry;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class JobIdentityTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-identity-");

    [Fact]
    public async Task ConcurrentObserversAgreeAndSeparateReprintsAndDevices()
    {
        var registry = ManagedDrivers.Registry(home.FullName);
        var a = registry.Add("a", "bambu", "lan", "localhost", null);
        var b = registry.Add("b", "bambu", "lan", "localhost", null);
        string time = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var status = new PrintStatus("RUNNING", "same", 20, 2, 10, null, null, null, "701", true);
        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            ManagedDrivers.Registry(home.FullName).Track(a, status, time))));
        var job = Assert.Single(all.Distinct(StringComparer.Ordinal));
        Assert.NotNull(job);
        Assert.NotEqual(job, registry.Track(b, status, time), StringComparer.Ordinal);
        Assert.Equal(job, registry.Track(a, status with { State = "PAUSE" }, time));
        Assert.Null(registry.Track(a, status with { State = "FAILED", Active = false }, time));
        Assert.Null(registry.Track(a, status, time));
        Assert.NotEqual(job, registry.Track(a, status with { DeviceTaskId = "702" }, time), StringComparer.Ordinal);
        Assert.Null(registry.Track(a, status with { DeviceTaskId = null }, time));
        registry.Remove("a");
        Assert.Throws<InvalidOperationException>(() => registry.Track(a, status, time));
    }

    [Fact]
    public void LateDeviceIdRequiresMatchingAcceptedTitleAndDifferentBaseline()
    {
        var registry = ManagedDrivers.Registry(home.FullName);
        var printer = registry.Add("a", "bambu", "lan", "localhost", null);
        registry.Accept(printer, "job-test", new("accepted", "ok", Evidence: new("unique title", "701")));
        var status = new PrintStatus("RUNNING", "unique title", 0, 0, 2, null, null, null, "701", true);
        string time = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Assert.Null(registry.Track(printer, status, time));
        Assert.Equal("job-test", registry.Track(printer, status with { DeviceTaskId = "702" }, time));
        Assert.NotEqual("job-test", registry.Track(printer, status with { JobName = "different", DeviceTaskId = "703" }, time), StringComparer.Ordinal);
    }

    public void Dispose() => home.Delete(recursive: true);
}
