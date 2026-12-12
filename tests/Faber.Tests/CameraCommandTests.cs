using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Printer scope output")]
public sealed class CameraCommandTests : IDisposable
{
    private const string Key = "fixture/lan";
    private const string Time = "2026-12-13T10:01:00.0000000+08:00";
    private const string Id = "cameras/4";
    private const string Jpeg = "/9j/4AAB/9k=";
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-camera-");
    private readonly TestCamera driver = new();
    private string Save => Path.Combine(home.FullName, "new.jpg");

    [Fact]
    public async Task UsesDriverSelectionWithoutReadingBeforeSnapshot()
    {
        await using var app = Build();
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, await app.RunAsync(["printer", "camera", "snapshot", "--printerName", "bench", "--save", Save]));
        }
        finally
        {
            Console.SetOut(previous);
        }

        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(Id, result.RootElement.GetProperty("cameraId").GetString());
        Assert.Equal(Time, result.RootElement.GetProperty("observedAt").GetString());
        Assert.Equal(Save, result.RootElement.GetProperty("save").GetString());
        Assert.Equal(Convert.FromBase64String(Jpeg), await File.ReadAllBytesAsync(Save));
        Assert.Null(Assert.Single(driver.Requests));
    }

    [Fact]
    public async Task ExplicitLiveIdIsPassedExactlyOnce()
    {
        await using var app = Build();
        Assert.Equal(0, await app.RunAsync(["printer", "camera", "live", "--printerName", "bench", "--camera", Id]));
        Assert.Equal(Id, Assert.Single(driver.Requests));
    }

    [Theory]
    [InlineData("live")]
    [InlineData("snapshot")]
    public async Task MissingMediaServiceDoesNotImplyMissingHardware(string operation)
    {
        await using var app = Build(withMedia: false);
        string[] flags = operation == "snapshot" ? ["--save", Save] : [];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.RunAsync(["printer", "camera", operation, "--printerName", "bench", .. flags]));
        Assert.Contains("驱动不支持相机操作", error.Message);
        Assert.Empty(driver.Requests);
        Assert.False(File.Exists(Save));
    }

    [Theory]
    [InlineData("cameras/5", Time, Jpeg)]
    [InlineData(Id, "2026-12-13T10:01:00.0000000", Jpeg)]
    [InlineData(Id, "invalid", Jpeg)]
    [InlineData(Id, Time, "not jpeg")]
    [InlineData(Id, Time, "MTIzNA==")]
    [InlineData("", Time, Jpeg)]
    public async Task RefusesInvalidSnapshotWithoutCreatingAFile(string cameraId, string observedAt, string data)
    {
        driver.Response = new(cameraId, observedAt, data);
        await using var app = Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(
            ["printer", "camera", "snapshot", "--printerName", "bench", "--camera", Id, "--save", Save]));
        Assert.False(File.Exists(Save));
    }

    [Fact]
    public async Task RejectsAnEmptyResolvedIdEvenWithoutAnExplicitCamera()
    {
        var frame = new CameraSnapshot("cameras/  ", Time, Jpeg);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CameraSnapshotFile.SaveAsync(frame, null, Save, CancellationToken.None));
        Assert.False(File.Exists(Save));
    }

    [Fact]
    public async Task PreservesExistingFileBeforeStartingCamera()
    {
        await using var app = Build();
        await File.WriteAllTextAsync(Save, "old");
        await Assert.ThrowsAsync<IOException>(() => app.RunAsync(
            ["printer", "camera", "snapshot", "--printerName", "bench", "--save", Save]));
        Assert.Empty(driver.Requests);
        Assert.Equal("old", await File.ReadAllTextAsync(Save));
    }

    [Theory]
    [InlineData("")]
    [InlineData("image.png")]
    public async Task RequiresNewJpegBeforeOpeningMedia(string path)
    {
        await using var app = Build();
        string[] flags = path.Length == 0 ? [] : ["--save", path];
        var error = await Assert.ThrowsAsync<ArgumentException>(() => app.RunAsync(
            ["printer", "camera", "snapshot", "--printerName", "bench", .. flags]));
        Assert.Contains("--save", error.Message);
        Assert.Empty(driver.Requests);
    }

    [Fact]
    public async Task RejectsBlankIdAndOversizedFrames()
    {
        await using var app = Build();
        await Assert.ThrowsAsync<ArgumentException>(() => app.RunAsync(
            ["printer", "camera", "live", "--printerName", "bench", "--camera", " "]));
        Assert.Empty(driver.Requests);
        var frame = new CameraSnapshot(Id, Time, new string('A', 12 * 1024 * 1024));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CameraSnapshotFile.SaveAsync(frame, null, Save, CancellationToken.None));
        Assert.False(File.Exists(Save));
    }

    [Fact]
    public async Task RenameRacePreservesTheConcurrentFileAndCleansTemporaryFile()
    {
        string path = CameraSnapshotFile.CheckPath(Save);
        await File.WriteAllTextAsync(path, "concurrent");
        await Assert.ThrowsAsync<IOException>(() => CameraSnapshotFile.SaveAsync(driver.Response, null, path, CancellationToken.None));
        Assert.Equal("concurrent", await File.ReadAllTextAsync(path));
        Assert.Single(home.EnumerateFiles());
    }

    [Fact]
    public async Task LostDirectoryOrCancellationDoesNotLeaveTemporaryFiles()
    {
        string path = CameraSnapshotFile.CheckPath(Save);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CameraSnapshotFile.SaveAsync(driver.Response, null, path, cancelled.Token));
        Assert.Empty(home.EnumerateFiles());
        string missing = Path.Combine(home.FullName, "missing", "camera.jpg");
        await Assert.ThrowsAsync<IOException>(() => CameraSnapshotFile.SaveAsync(driver.Response, null, missing, CancellationToken.None));
        Assert.Empty(home.EnumerateFileSystemInfos());
    }

    private CliApplication Build(bool withMedia = true)
    {
        var registry = new PrinterRegistry(home.FullName, null, ManagedDrivers.Create((Key, driver)));
        registry.Add("bench", "fixture", "lan", "localhost", null);
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { Key }));
        builder.Services.AddKeyedSingleton<IPrinterDriver>(Key, driver);
        if (withMedia)
            builder.Services.AddKeyedSingleton<IPrinterCameraDriver>(Key, driver);
        return PrinterApplication.Build(builder);
    }

    public void Dispose() => home.Delete(recursive: true);

    private sealed class TestCamera : IPrinterDriver, IPrinterCameraDriver
    {
        public CameraSnapshot Response { get; set; } = new(Id, Time, Jpeg);
        public List<string?> Requests { get; } = [];
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("相机操作不应调用单查。");

        public Task<CameraSnapshot> SnapshotAsync(string? cameraId, CancellationToken token)
        {
            Requests.Add(cameraId);
            return Task.FromResult(Response);
        }

        public Task LiveAsync(string? cameraId, CancellationToken token)
        {
            Requests.Add(cameraId);
            return Task.CompletedTask;
        }
    }
}
