using System.Diagnostics;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuCameraSessionTests
{
    private const string Active = """{"print":{"msg":0,"ipcam":{"support_liveview_cams":[4,5],"current_liveview":4,"liveview":{"local":"rtsps"}}}}""";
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
        var driver = new BambuCameraDriver(new Current(), broker.Port, 0, [broker.Root], _ => throw new InvalidOperationException());
        Task operation = live ? driver.LiveAsync(id, limit.Token) : driver.SnapshotAsync(id, limit.Token);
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
        var driver = new BambuCameraDriver(new Current(), broker.Port, rtsp.Port, [broker.Root, rtsp.Root], Media);
        var snapshot = live ? null : driver.SnapshotAsync(null, limit.Token);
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
        var driver = new BambuCameraDriver(new Current(), broker.Port, rtsp.Port, [broker.Root, rtsp.Root], Media);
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
        await using var rtsp = new RtspPrinter("auth");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        var driver = new BambuCameraDriver(new Current(), broker.Port, rtsp.Port, [broker.Root, rtsp.Root], Media, clock);
        var capture = driver.SnapshotAsync(null, limit.Token);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(Active, limit.Token);
        await rtsp.EarlyPacket.Task.WaitAsync(limit.Token);
        await clock.FirstVideoArrival.Task.WaitAsync(limit.Token);
        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.False(capture.IsCompleted);
        rtsp.ConfirmPlay.SetResult();
        Assert.Equal("1970-01-01T00:00:00.0000000+00:00", (await capture).ObservedAt);
    }

    [Fact]
    public async Task IncompletePacketsDoNotRefreshHandshakeBudget()
    {
        await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("no-params");
        using var limit = new CancellationTokenSource(Limit);
        var clock = new RtspClock();
        var driver = new BambuCameraDriver(new Current(), broker.Port, rtsp.Port, [broker.Root, rtsp.Root], Media, clock);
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
        var driver = new BambuCameraDriver(new Current(), broker.Port, 0, [wrongCode ? broker.Root : different], Media);
        var error = await Assert.ThrowsAsync<IOException>(() => driver.SnapshotAsync(null, limit.Token));
        Assert.Contains(wrongCode ? "访问码" : "证书", error.Message);
        Assert.DoesNotContain(RtspPrinter.Code, error.ToString());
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
        public string ReadCredential(string expectedDriverKey) => RtspPrinter.Code;
    }
}
