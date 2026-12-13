using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;
using SuperCli.Exceptions;

namespace Faber.Tests;

[CollectionDefinition("Printer scope output", DisableParallelization = true)]
public sealed class PrinterScopeOutputCollection;

[Collection("Printer scope output")]
public sealed class PrinterScopeTests : IDisposable
{
    private const string Diagnostic = "synthetic-cleanup-detail";
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-printer-scope-");

    [Fact]
    public async Task SinglePrinterErrorOmitsPrivateCleanupDetails()
    {
        await using var app = Build(() => throw new InvalidOperationException(Diagnostic));
        // This is the exception whose Message the CLI writes to stderr.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.RunAsync(["printer", "status", "--printerName", "first"]));
        Assert.DoesNotContain(Diagnostic, error.Message);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public async Task FleetIsolatesCleanupErrorsAndOmitsTheirPrivateDetails()
    {
        await using var app = Build(() => throw new InvalidOperationException(Diagnostic));
        using var output = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(output);
        try
        {
            Assert.Equal(1, await app.RunAsync(["printer", "status", "--output", "json"]));
        }
        finally
        {
            Console.SetOut(previous);
        }
        using var json = JsonDocument.Parse(output.ToString());
        var items = json.RootElement;
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("first", items[0].GetProperty("printerName").GetString());
        var error = items[0].GetProperty("error");
        Assert.Equal("query_failed", error.GetProperty("code").GetString());
        Assert.DoesNotContain(Diagnostic, error.GetProperty("message").GetString());
        Assert.Equal("second", items[1].GetProperty("status").GetProperty("printerName").GetString());
    }

    [Fact]
    public async Task CallerCancellationDuringCleanupWinsOverCleanupFailure()
    {
        using var cancellation = new CancellationTokenSource();
        await using var app = Build(() =>
        {
            cancellation.Cancel();
            throw new InvalidOperationException(Diagnostic);
        });
        await using var scope = app.CreateAsyncScope();
        var printer = scope.ServiceProvider.GetRequiredService<PrinterCommands>();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => printer.Status(cancellation.Token, "first"));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task SingleReadDriverHasNoOptionalCapabilities()
    {
        await using var app = Build();
        await using var scope = app.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var printer = services.GetRequiredService<PrinterRegistry>().Get("first");
        await services.GetRequiredService<PrinterSession>().RunAsync(printer, (target, _) =>
        {
            Assert.Null(target.Camera);
            Assert.Null(target.Control);
            Assert.Null(target.CameraStream);
            Assert.Null(target.Watch);
            return Task.FromResult(0);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeardownAfterAControlReceiptNeverSuggestsRepeatingTheAction(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        await using var app = Build(() =>
        {
            if (cancel) cancellation.Cancel();
            throw new InvalidOperationException(Diagnostic);
        }, configure: services => services.AddKeyedSingleton<IPrinterControlDriver>("moonraker/lan", new AcceptedAction()));
        await using var scope = app.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<PrinterCommands>();
        using var error = new StringWriter();
        var previous = Console.Error;
        try
        {
            Console.SetError(error);
            int exit = await command.Invoke("first", "motion/z", "jog", "deltaMm=1", cancellation.Token);
            Assert.Equal(cancel ? 130 : 1, exit);
        }
        finally
        {
            Console.SetError(previous);
        }
        using var json = JsonDocument.Parse(error.ToString());
        Assert.Equal("accepted", json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("xyz_ctrl", json.RootElement.GetProperty("command").GetString());
        Assert.DoesNotContain("稍后重试", error.ToString());
        Assert.DoesNotContain(Diagnostic, error.ToString());
    }

    private sealed class AcceptedAction : IPrinterControlDriver
    {
        public Task<PrinterControlResult> ExecuteAsync(PrinterControlRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new PrinterControlResult("accepted", "printer", "设备已接受。", "xyz_ctrl"));
    }

    [Fact]
    public async Task ResolvesRawCameraInPrinterScope()
    {
        var legacy = new LegacyCamera();
        int created = 0;
        int disposed = 0;
        await using var app = Build(configure: services =>
        {
            services.AddKeyedSingleton<IPrinterCameraDriver>("moonraker/lan", legacy);
            services.AddKeyedScoped<IPrinterCameraStreamDriver>("moonraker/lan", (_, _) =>
            {
                created++;
                return new RawCamera(() => disposed++);
            });
        });
        await using var scope = app.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var printer = provider.GetRequiredService<PrinterRegistry>().Get("first");
        await provider.GetRequiredService<PrinterSession>().RunAsync(printer, (target, _) =>
        {
            Assert.Same(legacy, target.Camera);
            Assert.NotNull(target.CameraStream);
            Assert.Same(target.CameraStream, target.CameraStream);
            Assert.Equal(1, created);
            Assert.Equal(0, disposed);
            return Task.FromResult(0);
        }, CancellationToken.None);
        Assert.Equal(1, disposed);
        Assert.Equal(0, legacy.PlayCalls);
    }

    [Fact]
    public async Task LegacyCameraCannotUseAnotherDriversRawStream()
    {
        var legacy = new LegacyCamera();
        await using var app = Build(configure: services =>
        {
            services.AddKeyedSingleton<IPrinterCameraDriver>("moonraker/lan", legacy);
            services.AddKeyedScoped<IPrinterCameraStreamDriver>("bambu/lan", (_, _) =>
                throw new InvalidOperationException("不应解析其他驱动的相机服务。"));
        });
        await using var scope = app.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var printer = provider.GetRequiredService<PrinterRegistry>().Get("first");
        await provider.GetRequiredService<PrinterSession>().RunAsync(printer, (target, _) =>
        {
            Assert.Same(legacy, target.Camera);
            Assert.Null(target.CameraStream);
            return Task.FromResult(0);
        }, CancellationToken.None);
        Assert.Equal(0, legacy.PlayCalls);
    }

    [Fact]
    public async Task WatchRemovesIssuedCredentialsFromTheEntireException()
    {
        const string accessCode = "synthetic-access-code";
        await using var app = Build(watch: current => new FailedWatch(current));
        await using var scope = app.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<PrinterRegistry>().SetAccessCode("first", accessCode);
        var command = scope.ServiceProvider.GetRequiredService<PrinterCommands>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => command.Watch("first", CancellationToken.None));
        Assert.Contains("认证数据", error.Message);
        Assert.DoesNotContain(accessCode, error.ToString());
    }

    [Fact]
    public async Task WatchCancellationInterruptsBlockedOutputAndDisposesTheScope()
    {
        bool cleaned = false;
        await using var app = Build(() => cleaned = true);
        await using var scope = app.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<PrinterCommands>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        using var output = new LineWriter(() =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        var previous = Console.Out;
        Console.SetOut(output);
        var watch = Task.Run(() => command.Watch("first", cancellation.Token), cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.True(cleaned);
        }
        finally
        {
            release.Set();
            Console.SetOut(previous);
            await ((Task)watch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task WatchClosesTheScopeOnOutputFailure()
    {
        bool cleaned = false;
        await using var app = Build(() => cleaned = true);
        await using var scope = app.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<PrinterCommands>();
        using var output = new LineWriter(() => throw new IOException(Diagnostic));
        var previous = Console.Out;
        Console.SetOut(output);
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => command.Watch("first", CancellationToken.None));
            Assert.Contains("输出", error.Message);
            Assert.True(cleaned);
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    private sealed class LineWriter(Action write) : StringWriter
    {
        public override void WriteLine(string? value) => write();
        public override void WriteLine(ReadOnlySpan<char> buffer) => write();
    }

    private sealed class FailedWatch(ICurrentPrinter current) : IPrinterWatchDriver
    {
        public Task<PrinterObservation> NextAsync(CancellationToken token) =>
            throw new PluginServiceException("fixture", nameof(IPrinterWatchDriver), nameof(NextAsync),
                $"测试认证数据 {current.ReadCredential("moonraker/lan")}");
    }

    private sealed class LegacyCamera : IPrinterCameraDriver
    {
        public int PlayCalls { get; private set; }

        public Task<CameraSnapshot> SnapshotAsync(string? cameraId, CancellationToken token) =>
            throw new NotSupportedException();

        public Task LiveAsync(string? cameraId, CancellationToken token)
        {
            PlayCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RawCamera(Action cleanup) : IPrinterCameraStreamDriver, IAsyncDisposable
    {
        public Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            cleanup();
            return ValueTask.CompletedTask;
        }
    }

    private CliApplication Build(Action? failCleanup = null, Func<ICurrentPrinter, IPrinterWatchDriver>? watch = null,
        Action<IServiceCollection>? configure = null)
    {
        var registry = ManagedDrivers.Registry(home.FullName);
        registry.Add("first", "moonraker", "lan", "first.local", null);
        registry.Add("second", "moonraker", "lan", "second.local", null);
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { "moonraker/lan" }));
        builder.Services.AddKeyedScoped<IPrinterDriver>("moonraker/lan", (sp, _) =>
            new StatusReader(sp.GetRequiredService<CurrentPrinter>().GetTarget("moonraker/lan").Name == "first"
                ? failCleanup : null));
        if (watch is not null)
            builder.Services.AddKeyedScoped<IPrinterWatchDriver>("moonraker/lan", (sp, _) => watch(sp.GetRequiredService<CurrentPrinter>()));
        configure?.Invoke(builder.Services);
        return PrinterApplication.Build(builder);
    }

    private sealed class StatusReader(Action? cleanup) : IPrinterDriver, IAsyncDisposable
    {
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            var snapshot = new SnapshotBuilder("2026-01-01T00:00:00.0000000+00:00");
            foreach (string section in request.Sections)
                snapshot.SetCoverage(section, section == "status" ? "complete" : "unsupported");
            snapshot.Root.Add(FaberComponents.PrintStatus, new("idle", null, null, null, null, null, null, null));
            return Task.FromResult(snapshot.Build());
        }

        public ValueTask DisposeAsync()
        {
            cleanup?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose() => home.Delete(recursive: true);
}
