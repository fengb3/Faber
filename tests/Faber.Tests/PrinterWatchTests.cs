using System.Text.Json;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class PrinterWatchTests
{
    [Fact]
    public async Task PollsAfterEachReadAndSkipsTimeAndOrderingOnlyChanges()
    {
        var driver = new Reports();
        int waits = 0;
        Task Delay(TimeSpan interval, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(TimeSpan.FromSeconds(2), interval);
            Assert.Equal(++waits, driver.Reads);
            return Task.CompletedTask;
        }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var changes = PrinterWatch.ObserveAsync(driver, null, Delay, stop.Token).GetAsyncEnumerator();
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(0, waits);
        string before = PrinterWatch.Format(changes.Current, markdown: false);
        Assert.DoesNotContain("\n", before);
        Assert.Equal(10, Progress(before));
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(11, Progress(PrinterWatch.Format(changes.Current, markdown: false)));
        Assert.Equal(2, waits);
        Assert.Contains("11%", PrinterWatch.Format(changes.Current, markdown: true));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await changes.MoveNextAsync());
        Assert.Equal(3, driver.Reads);
    }

    [Fact]
    public async Task UsesContinuousDriverAndValidatesEveryFrame()
    {
        var driver = new Reports();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var changes = PrinterWatch.ObserveAsync(driver, driver, Task.Delay, stop.Token).GetAsyncEnumerator();
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(10, Progress(PrinterWatch.Format(changes.Current, markdown: false)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await changes.MoveNextAsync());
        Assert.Equal(0, driver.Reads);
    }

    private static int Progress(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(3, root.GetProperty("sections").GetArrayLength());
        return root.GetProperty("entities")[0].GetProperty("components").EnumerateArray()
            .Single(c => c.GetProperty("type").GetString() == "faber.print-status").GetProperty("payload")
            .GetProperty("progressPercent").GetInt32();
    }

    private sealed class Reports : IPrinterDriver, IPrinterWatchDriver
    {
        private int next;
        public int Reads { get; private set; }
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);

        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal(["status", "temperatures", "errors"], request.Sections);
            return Task.FromResult(Make(++Reads));
        }

        public Task<PrinterObservation> NextAsync(CancellationToken token) =>
            Task.FromResult(++next == 1 ? Make(1) : Make(2) with { Sections = [] });

        private static PrinterObservation Make(int index)
        {
            var builder = new SnapshotBuilder(DateTimeOffset.UnixEpoch.AddSeconds(index).ToString("O"));
            builder.Root.Add(FaberComponents.PrintStatus, new("PRINTING", null, index < 3 ? 10 : 11, null, null, null, 220, 60));
            builder.SetCoverage("status", "complete");
            builder.SetCoverage("temperatures", "unsupported");
            builder.SetCoverage("errors", "unsupported");
            var result = builder.Build();
            var root = result.Entities[0];
            var payload = index == 2 ? """{ "b": [2], "a": 1 }""" : """{"a":1,"b":[2]}""";
            var extra = new PrinterComponent("fixture.extra", 1, payload);
            result.Entities[0] = root with { Components = index == 2 ? [extra, .. root.Components] : [.. root.Components, extra] };
            if (index == 2) Array.Reverse(result.Sections);
            return result;
        }
    }
}
