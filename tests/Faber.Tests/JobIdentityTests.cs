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
        Assert.StartsWith("job-", job, StringComparison.Ordinal);
        var otherPrinter = registry.Track(b, status, time);
        Assert.StartsWith("job-", otherPrinter, StringComparison.Ordinal);
        Assert.NotEqual(job, otherPrinter, StringComparer.Ordinal);
        Assert.Equal(otherPrinter, ReadAgain("b", status, time));
        Assert.Equal(job, registry.Track(a, status with { State = "PAUSE" }, time));
        Assert.Equal(job, ReadAgain("a", status, time));
        Assert.Null(registry.Track(a, status with { State = "FAILED", Active = false }, time));
        Assert.Null(registry.Track(a, status, time));
        var reprint = status with { DeviceTaskId = "702" };
        var newJob = registry.Track(a, reprint, time);
        Assert.StartsWith("job-", newJob, StringComparison.Ordinal);
        Assert.NotEqual(job, newJob, StringComparer.Ordinal);
        Assert.NotEqual(otherPrinter, newJob, StringComparer.Ordinal);
        Assert.Equal(newJob, ReadAgain("a", reprint, time));
        Assert.Null(registry.Track(a, status with { DeviceTaskId = null }, time));
        Assert.Equal(newJob, ReadAgain("a", reprint, time));
        registry.Remove("a");
        Assert.Throws<InvalidOperationException>(() => registry.Track(a, status, time));
    }

    [Fact]
    public void PanelReprintKeepsItsOwnIdWhenTheTitleStillContainsThePreviousSubmissionId()
    {
        var registry = ManagedDrivers.Registry(home.FullName);
        var printer = registry.Add("a", "bambu", "lan", "localhost", null);
        string submitted = PrinterRegistry.NewJobId();
        string title = $"pair [{submitted}]";
        registry.Accept(printer, submitted, new("accepted", "ok", "701", new(title, "700")));
        var start = DateTimeOffset.UtcNow;
        string At(int seconds) => start.AddSeconds(seconds).ToString("O", CultureInfo.InvariantCulture);

        var original = new PrintStatus("RUNNING", title, 20, 2, 10, null, null, null, "701", true);
        Assert.Equal(submitted, registry.Track(printer, original, At(0)));
        Assert.Null(registry.Track(printer, original with { State = "FAILED", Active = false }, At(2)));

        var reprint = original with { DeviceTaskId = "702" };
        var panelJob = registry.Track(printer, reprint, At(3));
        Assert.StartsWith("job-", panelJob, StringComparison.Ordinal);
        Assert.NotEqual(submitted, panelJob, StringComparer.Ordinal);
        Assert.Equal(panelJob, ReadAgain("a", reprint, At(4)));
        Assert.Null(registry.Track(printer, original, At(1)));
        Assert.Equal(panelJob, ReadAgain("a", reprint with { State = "PAUSE" }, At(5)));
        Assert.Equal(panelJob, ReadAgain("a", reprint, At(6)));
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
        var confirmed = status with { DeviceTaskId = "702" };
        Assert.Equal("job-test", registry.Track(printer, confirmed, time));
        Assert.Equal("job-test", ReadAgain("a", confirmed, time));
        var external = status with { JobName = "different", DeviceTaskId = "703" };
        var externalJob = registry.Track(printer, external, time);
        Assert.StartsWith("job-", externalJob, StringComparison.Ordinal);
        Assert.NotEqual("job-test", externalJob, StringComparer.Ordinal);
        Assert.Equal(externalJob, ReadAgain("a", external, time));
    }

    private string? ReadAgain(string printerName, PrintStatus status, string time)
    {
        var observer = ManagedDrivers.Registry(home.FullName);
        return observer.Track(observer.Get(printerName), status, time);
    }

    public void Dispose() => home.Delete(recursive: true);
}
