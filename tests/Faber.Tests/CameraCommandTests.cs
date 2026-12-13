using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Printer scope output")]
public sealed class CameraCommandTests : IDisposable
{
    private const string Key = "fixture/lan";
    private const string Id = "cameras/4";
    private static readonly byte[] First = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 0xff, 0, 0x80];
    private static readonly byte[] Second = [0, 0, 1, 0x41, 0x80];
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-camera-");
    private readonly TestCamera driver = new();
    private readonly Receiver received = new();

    [Fact]
    public async Task SnapshotWritesOneAccessUnit()
    {
        await using var app = Build();
        using var text = new StringWriter();
        var previous = Console.Out;
        try
        {
            Console.SetOut(text);
            Assert.Equal(0, await app.RunAsync(["printer", "camera", "snapshot", "--printerName", "bench"]));
        }
        finally
        {
            Console.SetOut(previous);
        }
        Assert.Empty(text.ToString());
        Assert.Equal(First, received.ToArray());
        Assert.Null(Assert.Single(driver.Requests));
        Assert.Equal(1, driver.Snapshots);
        Assert.Equal(0, driver.LegacyCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Id)]
    public async Task LivePinsTheFirstLensAndStopsOnReaderClose(string? id)
    {
        received.CloseAfter = 2;
        await using var app = Build();
        string[] options = id is null ? [] : ["--camera", id];
        Assert.Equal(0, await app.RunAsync(["printer", "camera", "live", "--printerName", "bench", .. options]));
        Assert.Equal<byte>([.. First, .. Second], received.ToArray());
        Assert.Equal([id, Id, Id], driver.Requests);
        Assert.Equal(0, driver.Snapshots);
        Assert.Equal(0, driver.LegacyCalls);
    }

    [Theory]
    [InlineData("connected", false)]
    [InlineData("disconnect", false)]
    [InlineData("switch", false)]
    [InlineData("switch", true)]
    public async Task LiveOnlyAcceptsReaderCloseWhileSourceIsValid(string source, bool writeTimeout)
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(RtspPrinter.Serial, RtspPrinter.Code);
        await using var rtsp = new RtspPrinter("raw");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var app = Build(openStream: () => BambuCameraSessionTests.Stream(broker, rtsp));
        received.CloseAfter = 1;
        received.BeforeClose = async () =>
        {
            if (source == "connected")
                return;
            if (source == "disconnect")
                await broker.StopAsync();
            else
                await broker.ReportAsync("""{"print":{"msg":1,"ipcam":{"current_liveview":5}}}""", limit.Token);
            // Hold the second write until the driver observes the failure and releases RTSPS.
            await rtsp.ConnectionClosed.WaitAsync(limit.Token);
            if (writeTimeout)
                throw new TimeoutException();
        };

        var live = app.RunAsync(["printer", "camera", "live", "--printerName", "bench"]);
        await broker.Request.Task.WaitAsync(limit.Token);
        await broker.ReportAsync(BambuCameraSessionTests.Active, limit.Token);
        rtsp.ConfirmPlay.SetResult();

        if (source == "connected")
            Assert.Equal(0, await live.WaitAsync(limit.Token));
        else if (writeTimeout)
            Assert.Contains("写入超时", (await Assert.ThrowsAsync<IOException>(() => live.WaitAsync(limit.Token))).Message);
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => live.WaitAsync(limit.Token));
            Assert.Contains("驱动", error.Message);
            Assert.DoesNotContain(RtspPrinter.Code, error.ToString());
        }
        Assert.NotEmpty(received.ToArray());
        await rtsp.ConnectionClosed.WaitAsync(limit.Token);
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("live")]
    public async Task FailureBeforeFirstFlushIsNeverNormal(string action)
    {
        received.CloseAfter = 0;
        await using var app = Build();
        await Assert.ThrowsAsync<IOException>(() => app.RunAsync(["printer", "camera", action, "--printerName", "bench"]));
        Assert.Empty(received.ToArray());
        Assert.Single(driver.Requests);
        Assert.Equal(0, driver.LegacyCalls);
    }

    [Theory]
    [InlineData("snapshot", false)]
    [InlineData("live", false)]
    [InlineData("snapshot", true)]
    [InlineData("live", true)]
    public async Task MissingRawServiceNeverFallsBack(string action, bool withLegacy)
    {
        await using var app = Build(withStream: false, withLegacy: withLegacy);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.RunAsync(["printer", "camera", action, "--printerName", "bench"]));
        Assert.Contains("原始", error.Message);
        Assert.Contains("驱动", error.Message);
        AssertNoMedia();
    }

    [Theory]
    [InlineData("snapshot", "不支持相机")]
    [InlineData("live", "实况已关闭")]
    public async Task PreservesDeviceRefusalWithoutOutput(string action, string message)
    {
        driver.Denied = message;
        await using var app = Build();
        var error = await Assert.ThrowsAsync<IOException>(() => app.RunAsync(["printer", "camera", action, "--printerName", "bench"]));
        Assert.Equal(message, error.Message);
        Assert.Empty(received.ToArray());
        Assert.Equal(0, driver.LegacyCalls);
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("live")]
    public async Task RejectsWrongLensBeforeWriting(string action)
    {
        await using var app = Build();
        await Assert.ThrowsAsync<IOException>(() =>
            app.RunAsync(["printer", "camera", action, "--printerName", "bench", "--camera", "cameras/5"]));
        Assert.Equal("cameras/5", Assert.Single(driver.Requests));
        Assert.Empty(received.ToArray());
        Assert.Equal(0, driver.LegacyCalls);
    }

    [Fact]
    public async Task ChangedSourceStopsLiveBeforeWritingNextFrame()
    {
        driver.NextId = "cameras/5";
        await using var app = Build();
        await Assert.ThrowsAsync<IOException>(() => app.RunAsync(["printer", "camera", "live", "--printerName", "bench"]));
        Assert.Equal(First, received.ToArray());
        Assert.Equal([null, Id], driver.Requests);
        Assert.Equal(0, driver.LegacyCalls);
    }

    [Fact]
    public async Task RejectsTerminalBeforeLookingUpPrinter()
    {
        await using var app = Build(terminal: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.RunAsync(["printer", "camera", "snapshot", "--printerName", "missing"]));
        Assert.Contains("管道", error.Message);
        AssertNoMedia();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("4")]
    [InlineData("cameras/4/5")]
    public async Task RejectsInvalidCameraBeforeOpeningOutput(string id)
    {
        await using var app = Build(terminal: true);
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            app.RunAsync(["printer", "camera", "live", "--printerName", "bench", "--camera", id]));
        Assert.Contains("--camera", error.Message);
        AssertNoMedia();
    }

    private void AssertNoMedia()
    {
        Assert.Empty(received.ToArray());
        Assert.Empty(driver.Requests);
        Assert.Equal(0, driver.LegacyCalls);
    }

    private CliApplication Build(bool withStream = true, bool withLegacy = true, bool terminal = false,
        Func<IPrinterCameraStreamDriver>? openStream = null)
    {
        var registry = new PrinterRegistry(home.FullName, null, ManagedDrivers.Create((Key, driver)));
        registry.Add("bench", "fixture", "lan", "localhost", null);
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { Key }));
        builder.Services.AddSingleton<Func<CameraOutput>>(() => terminal ? CameraOutput.Open(false, 0) : new(received));
        builder.Services.AddKeyedSingleton<IPrinterDriver>(Key, driver);
        if (openStream is not null)
            builder.Services.AddKeyedScoped<IPrinterCameraStreamDriver>(Key, (_, _) => openStream());
        else if (withStream)
            builder.Services.AddKeyedSingleton<IPrinterCameraStreamDriver>(Key, driver);
        if (withLegacy)
            builder.Services.AddKeyedSingleton<IPrinterCameraDriver>(Key, driver);
        return PrinterApplication.Build(builder);
    }

    public void Dispose()
    {
        received.Dispose();
        home.Delete(recursive: true);
    }

    private sealed class Receiver : MemoryStream
    {
        public int CloseAfter { get; set; } = int.MaxValue;

        public Func<Task>? BeforeClose { get; set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (CloseAfter-- == 0)
            {
                if (BeforeClose is not null)
                    await BeforeClose();
                throw new IOException("断管", OperatingSystem.IsWindows() ? unchecked((int)0x8007006D) : 32);
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class TestCamera : IPrinterDriver, IPrinterCameraStreamDriver, IPrinterCameraDriver
    {
        public string? Denied { get; set; }
        public string NextId { get; set; } = Id;
        public int Snapshots { get; private set; }
        public int LegacyCalls { get; private set; }
        public List<string?> Requests { get; } = [];
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("相机操作不应调用单查。");

        public Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token)
        {
            Snapshots++;
            return NextAsync(cameraId, token);
        }

        public Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token)
        {
            Requests.Add(cameraId);
            if (Denied is not null)
                throw new IOException(Denied);
            if (Requests.Count > 3)
                throw new InvalidOperationException("不应再请求帧。");
            bool first = Requests.Count == 1;
            return Task.FromResult(new CameraStreamFrame(first ? Id : NextId, "2026-12-13T10:01:00.0000000+08:00",
                "h264-annex-b", first, Convert.ToBase64String(first ? First : Second)));
        }

        Task<CameraSnapshot> IPrinterCameraDriver.SnapshotAsync(string? cameraId, CancellationToken token)
        {
            LegacyCalls++;
            throw new InvalidOperationException("不应调用旧截图。");
        }

        public Task LiveAsync(string? cameraId, CancellationToken token)
        {
            LegacyCalls++;
            throw new InvalidOperationException("不应调用旧播放。");
        }
    }
}
