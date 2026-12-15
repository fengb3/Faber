using System.Net.Sockets;

namespace Faber.Tests;

public sealed class BrokerPrinterTests
{
    [Fact]
    public async Task ReaderResetDuringRelayShutdownDoesNotMaskCameraResult()
    {
        using var stop = new CancellationTokenSource();
        var pendingRead = Task.Delay(Timeout.InfiniteTimeSpan, stop.Token);
        var completion = BrokerPrinter.CompleteRelayAsync(Reset(), pendingRead, stop.Token);
        Assert.False(completion.IsCompleted);
        await stop.CancelAsync();
        await completion;
    }

    [Fact]
    public async Task ActiveRelayStillReportsConnectionReset()
    {
        await Assert.ThrowsAsync<IOException>(() =>
            BrokerPrinter.CompleteRelayAsync(Reset(), Task.CompletedTask, CancellationToken.None));
    }

    [Fact]
    public async Task ShutdownDoesNotHideOtherRelayErrors()
    {
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var failure = new IOException("copy failed");
        await Assert.ThrowsAsync<IOException>(() =>
            BrokerPrinter.CompleteRelayAsync(Reset(), Task.FromException(failure), stop.Token));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            BrokerPrinter.CompleteRelayAsync(Task.FromException(failure), Task.FromCanceled(stop.Token), stop.Token));
        Assert.Same(failure, error);
    }

    private static Task Reset() =>
        Task.FromException(new IOException("peer reset", new SocketException((int)SocketError.ConnectionReset)));
}
