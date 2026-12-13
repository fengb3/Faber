namespace Faber.Tests;

[Collection("Access code environment")]
public sealed class CameraMediaTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RawFramesNeverLaunchMediaTools(bool live, bool withTools)
    {
        var directory = Directory.CreateTempSubdirectory("faber-media-");
        string? previousPath = Environment.GetEnvironmentVariable("PATH");
        string? previousTrace = Environment.GetEnvironmentVariable("DOTNET_HOST_TRACE");
        string? previousFile = Environment.GetEnvironmentVariable("DOTNET_HOST_TRACEFILE");
        try
        {
            string marker = Path.Combine(directory.FullName, "tool-called.log");
            if (withTools)
            {
                // The .NET 10 apphost writes a trace on startup, before loading its managed assembly.
                string extension = OperatingSystem.IsWindows() ? ".exe" : "";
                string host = Path.Combine(AppContext.BaseDirectory, "faber" + extension);
                File.Copy(host, Path.Combine(directory.FullName, "ffmpeg" + extension));
                File.Copy(host, Path.Combine(directory.FullName, "ffplay" + extension));
            }
            Environment.SetEnvironmentVariable("PATH", directory.FullName);
            Environment.SetEnvironmentVariable("DOTNET_HOST_TRACE", "1");
            Environment.SetEnvironmentVariable("DOTNET_HOST_TRACEFILE", marker);

            await using var broker = await BrokerPrinter.StartAsync(RtspPrinter.Serial, RtspPrinter.Code);
            await using var rtsp = new RtspPrinter("raw");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using (var driver = BambuCameraSessionTests.Stream(broker, rtsp))
            {
                var request = live ? driver.NextAsync(null, limit.Token) : driver.SnapshotAsync(null, limit.Token);
                await broker.Request.Task.WaitAsync(limit.Token);
                await broker.ReportAsync(BambuCameraSessionTests.Active, limit.Token);
                await rtsp.EarlyPacket.Task.WaitAsync(limit.Token);
                await broker.ReportAsync("""{"print":{"msg":1,"mc_percent":50}}""", limit.Token);
                rtsp.ConfirmPlay.SetResult();
                var frame = await request;
                Assert.NotEmpty(CameraFrameValidation.Decode(frame, "cameras/4", true));
                Assert.Equal(1, broker.ConnectCount);
                Assert.Equal(1, broker.RequestCount);
                Assert.Equal(1, rtsp.AuthenticatedDescribeCount);
            }
            Assert.False(File.Exists(marker));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Environment.SetEnvironmentVariable("DOTNET_HOST_TRACE", previousTrace);
            Environment.SetEnvironmentVariable("DOTNET_HOST_TRACEFILE", previousFile);
            directory.Delete(recursive: true);
        }
    }
}
