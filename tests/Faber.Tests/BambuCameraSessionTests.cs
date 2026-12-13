using System.Diagnostics;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuCameraSessionTests
{
    private const string Active = """{"print":{"msg":0,"ipcam":{"support_liveview_cams":[4,5],"current_liveview":4,"liveview":{"local":"rtsps"}}}}""";
    private static readonly byte[] Key = [0, 0, 0, 1, 0x67, 1, 2, 0, 0, 0, 1, 0x68, 3, 4, 0, 0, 0, 1, 0x65, 0x88];
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(true, """{"print":{"msg":0,"ipcam":{"rtsp_url":"disable"}}}""", null, "已关闭")]
    [InlineData(false, """{"print":{"msg":0,"ipcam":{"rtsp_url":"disable"}}}""", null, "已关闭")]
    [InlineData(false, """{"print":{"msg":0,"gcode_state":"IDLE"}}""", null, "无法确认")]
    [InlineData(true, Active, "cameras/5", "先在打印机")]
    [InlineData(false, Active, "cameras/6", "未找到")]
    public async Task DeniedOperationNeverResolvesMedia(bool live, string report, string? id, string reason)
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        using var limit = new CancellationTokenSource(Limit);
        await using var driver = new BambuCameraDriver(
            new Current(), broker.Port, 0, [broker.Root], _ => throw new InvalidOperationException());
        Task operation = live ? driver.NextAsync(id, limit.Token) : driver.SnapshotAsync(id, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(report, limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => operation);
        Assert.Contains(reason, error.Message);
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(1, broker.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsesOneAuthenticatedSubscriptionAndOneStream(bool live)
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("auth");
        using var limit = new CancellationTokenSource(Limit);
        await using var driver = new BambuCameraDriver(new Current(), broker.Port, rtsp.Port, [broker.Root, rtsp.Root], Media);
        var snapshot = live ? null : ((IPrinterCameraDriver)driver).SnapshotAsync(null, limit.Token);
        Task action = snapshot ?? driver.LiveAsync("cameras/4", limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(Active, limit.Token);
        await rtsp.EarlyPacket.Task.WaitAsync(limit.Token);
        await broker.ReportAsync("""{"print":{"msg":1,"mc_percent":50}}""", limit.Token);
        rtsp.ConfirmPlay.SetResult();
        await action;
        if (snapshot is not null)
        {
            var result = await snapshot;
            Assert.Equal("cameras/4", result.CameraId);
            Assert.Equal("/9j/4AAB/9k=", result.JpegBase64);
        }
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(1, broker.RequestCount);
        Assert.Equal(1, rtsp.AuthenticatedDescribeCount);
    }

    [Theory]
    [InlineData("""{"print":{"msg":1,"ipcam":{"current_liveview":5}}}""")]
    [InlineData("""{"print":{"msg":0,"gcode_state":"RUNNING"}}""")]
    [InlineData("""{"print":{"msg":1,"ipcam":{"rtsp_url":"disable"}}}""")]
    [InlineData(null)]
    public async Task LostSourceAbortsPendingStream(string? change)
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("auth");
        using var limit = new CancellationTokenSource(Limit);
        await using var driver = Stream(broker, rtsp);
        var capture = driver.SnapshotAsync(null, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(Active, limit.Token);
        await rtsp.EarlyPacket.Task.WaitAsync(limit.Token);
        if (change is null)
            await broker.StopAsync();
        else
            await broker.ReportAsync(change, limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => capture);
        Assert.Contains(change is null ? "断开" : "镜头", error.Message);
        Assert.DoesNotContain(RtspPrinter.Code, error.ToString());
    }

    [Fact]
    public async Task SnapshotUsesEarlyFrameArrivalEvenWhenPlayConfirmationIsDelayed()
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        await using var driver = Stream(broker, rtsp, clock);
        var capture = driver.SnapshotAsync(null, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(Active, limit.Token);
        await rtsp.EarlyPacket.Task.WaitAsync(limit.Token);
        await clock.FirstVideoArrival.Task.WaitAsync(limit.Token);
        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.False(capture.IsCompleted);
        rtsp.ConfirmPlay.SetResult();
        var frame = await capture;
        Assert.Equal("1970-01-01T00:00:00.0000000+00:00", frame.ObservedAt);
        Assert.Equal(Key, CameraFrameValidation.Decode(frame, "cameras/4", true));
        await rtsp.ConnectionClosed.WaitAsync(limit.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => driver.NextAsync(null, limit.Token));
    }

    [Fact]
    public async Task IncompletePacketsDoNotRefreshHandshakeBudget()
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("no-params");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        await using var driver = Stream(broker, rtsp, clock);
        var capture = driver.SnapshotAsync(null, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(Active, limit.Token);
        await rtsp.EarlyPacket.Task.WaitAsync(limit.Token);
        clock.Advance(TimeSpan.FromSeconds(17));
        rtsp.ConfirmPlay.SetResult();
        await clock.ReadingMedia.Task.WaitAsync(limit.Token);
        clock.Advance(TimeSpan.FromSeconds(4));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => capture);
        Assert.Contains("完整相机画面", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreservesInitialBrokerFailure(bool wrongCode)
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, wrongCode ? "other" : RtspPrinter.Code);
        using var different = BrokerPrinter.CreateRoot();
        using var limit = new CancellationTokenSource(Limit);
        await using var driver = new BambuCameraDriver(
            new Current(), broker.Port, 0, [wrongCode ? broker.Root : different], Media);
        var error = await Assert.ThrowsAsync<IOException>(() => driver.SnapshotAsync(null, limit.Token));
        Assert.Contains(wrongCode ? "访问码" : "证书", error.Message);
        Assert.DoesNotContain(RtspPrinter.Code, error.ToString());
    }

    [Fact]
    public async Task RawFramesShareOneVerifiedSource()
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        await using var stream = Stream(broker, rtsp, clock);
        using var firstCall = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var first = await StartLiveAsync(stream, broker, rtsp, firstCall.Token);
        Assert.Equal("cameras/4", first.CameraId);
        Assert.Equal(Key, CameraFrameValidation.Decode(first, "cameras/4", true));

        await firstCall.CancelAsync();
        clock.Advance(TimeSpan.FromSeconds(21));
        var second = await stream.NextAsync("cameras/4", limit.Token);
        Assert.False(second.IsKeyFrame);
        Assert.Equal<byte>([0, 0, 0, 1, 0x41, 2], CameraFrameValidation.Decode(second, first.CameraId, false));
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(1, broker.RequestCount);
        Assert.Equal(1, rtsp.AuthenticatedDescribeCount);
    }

    [Theory]
    [InlineData("raw-keepalive", true)]
    [InlineData("raw-skipped-keepalive", false)]
    public async Task PausedConsumerStillChecksEveryShortKeepAliveReply(string scenario, bool allReplied)
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter(scenario);
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        await using var stream = Stream(broker, rtsp, clock);
        var first = await StartLiveAsync(stream, broker, rtsp, limit.Token);

        // The negotiated six-second session needs two probes during a seven-second write.
        clock.Advance(TimeSpan.FromSeconds(3));
        await rtsp.WaitForKeepAliveAsync(limit.Token);
        clock.Advance(TimeSpan.FromSeconds(4));
        await rtsp.WaitForKeepAliveAsync(limit.Token);

        var next = stream.NextAsync(null, limit.Token);
        if (allReplied)
        {
            var second = CameraFrameValidation.Decode(await next, first.CameraId, false);
            Assert.Equal<byte>([0, 0, 0, 1, 0x41, 2], second);
        }
        else
            Assert.Contains("CSeq", (await Assert.ThrowsAsync<IOException>(() => next)).Message);
        Assert.Equal(1, rtsp.AuthenticatedDescribeCount);
    }

    [Fact]
    public async Task RepeatedPausesPreserveMediaAheadOfKeepAliveReplies()
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw-backlog");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        await using var stream = Stream(broker, rtsp, clock);
        var first = await StartLiveAsync(stream, broker, rtsp, limit.Token);

        // Frames 2 through 4 precede all nine responses. Frame 5 follows the last one.
        for (byte frame = 2; frame <= 4; frame++)
        {
            for (int ping = 0; ping < 3; ping++)
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                await rtsp.WaitForKeepAliveAsync(limit.Token);
            }
            var next = await stream.NextAsync(null, limit.Token);
            Assert.Equal<byte>([0, 0, 0, 1, 0x41, frame], CameraFrameValidation.Decode(next, first.CameraId, false));
        }
        var last = await stream.NextAsync(null, limit.Token);
        Assert.Equal<byte>([0, 0, 0, 1, 0x41, 5], CameraFrameValidation.Decode(last, first.CameraId, false));
        Assert.Equal(1, rtsp.AuthenticatedDescribeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchWhileConsumerPausedIsTerminal(bool disconnect)
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw");
        using var limit = new CancellationTokenSource(Limit);
        await using var stream = Stream(broker, rtsp);
        await StartLiveAsync(stream, broker, rtsp, limit.Token);
        if (disconnect)
            await broker.StopAsync();
        else
        {
            await broker.ReportAsync("""{"print":{"msg":1,"ipcam":{"current_liveview":5}}}""", limit.Token);
            await broker.ReportAsync(Active, limit.Token);
        }

        // The driver must release the media connection even with no pending read.
        await rtsp.ConnectionClosed.WaitAsync(limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => stream.NextAsync(null, limit.Token));
        Assert.Contains(disconnect ? "断开" : "镜头", error.Message);
        await Assert.ThrowsAsync<IOException>(() => stream.NextAsync(null, limit.Token));
        Assert.Equal(1, broker.ConnectCount);
    }

    [Fact]
    public async Task LiveRejectsOverlappingCallsAndChangesToTheSelectedSource()
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw");
        using var limit = new CancellationTokenSource(Limit);
        await using var stream = Stream(broker, rtsp);
        var pending = stream.NextAsync(null, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stream.NextAsync(null, limit.Token));
        await broker.ReportAsync(Active, limit.Token);
        rtsp.ConfirmPlay.SetResult();
        await pending;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stream.SnapshotAsync(null, limit.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stream.NextAsync("cameras/5", limit.Token));
        await stream.DisposeAsync();
        await rtsp.ConnectionClosed.WaitAsync(limit.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingPendingReadOrDisposingScopeReleasesStream(bool dispose)
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw");
        using var limit = new CancellationTokenSource(Limit);
        await using var stream = Stream(broker, rtsp);
        await StartLiveAsync(stream, broker, rtsp, limit.Token);
        await stream.NextAsync(null, limit.Token);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var pending = stream.NextAsync(null, call.Token);
        Assert.False(pending.IsCompleted);
        if (dispose)
            await stream.DisposeAsync().AsTask().WaitAsync(limit.Token);
        else
            await call.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        if (!dispose)
            Assert.Equal(call.Token, error.CancellationToken);
        await rtsp.Teardown.Task.WaitAsync(limit.Token);
        await rtsp.ConnectionClosed.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task FaultedKeepAliveStillClosesTheMediaConnection()
    {
        await using var rtsp = new RtspPrinter("no-media");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock { OnFeedbackTimerDisposed = () => throw new InvalidOperationException() };
        var session = await BambuRtspSession.OpenAsync("127.0.0.1", RtspPrinter.Serial, RtspPrinter.Code, rtsp.Port,
            [rtsp.Root], limit.Token, clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        await rtsp.ConnectionClosed.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task PreCancelledReadNeverBindsThePrinter()
    {
        var current = new Current();
        await using var stream = new BambuCameraDriver(current, 0, 0, [], _ => throw new InvalidOperationException());
        using var call = new CancellationTokenSource();
        await call.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.NextAsync(null, call.Token));
        Assert.Equal(call.Token, error.CancellationToken);
        Assert.False(current.CredentialRead);
    }

    private static BambuCameraDriver Stream(BrokerPrinter broker, RtspPrinter rtsp, TimeProvider? clock = null) =>
        new(new Current(), broker.Port, rtsp.Port, [broker.Root, rtsp.Root], _ => throw new InvalidOperationException(), clock);

    private static async Task<CameraStreamFrame> StartLiveAsync(
        BambuCameraDriver stream, BrokerPrinter broker, RtspPrinter rtsp, CancellationToken token)
    {
        var first = stream.NextAsync(null, token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Active, token);
        rtsp.ConfirmPlay.SetResult();
        return await first;
    }

    private static CameraMedia Media(bool live) => new(info =>
    {
        info.FileName = OperatingSystem.IsWindows() ? "python" : "python3";
        info.ArgumentList.Clear();
        info.ArgumentList.Add("-I");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(live ? "import sys;sys.stdin.buffer.read(1)" :
            "import sys;sys.stdin.buffer.read();sys.stdout.buffer.write(bytes.fromhex('ffd8ffe00001ffd9'))");
        return Process.Start(info)!;
    });

    private sealed class Current : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => new("bench", new("127.0.0.1", RtspPrinter.Serial));
        public bool CredentialRead { get; private set; }
        public string ReadCredential(string expectedDriverKey)
        {
            CredentialRead = true;
            return RtspPrinter.Code;
        }
    }
}
