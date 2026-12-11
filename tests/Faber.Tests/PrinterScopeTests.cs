using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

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

    private CliApplication Build(Action failCleanup)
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
        return PrinterApplication.Build(builder);
    }

    private sealed class StatusReader(Action? cleanup) : IPrinterDriver, IAsyncDisposable
    {
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            var snapshot = new SnapshotBuilder("2026-01-01T00:00:00.0000000+00:00");
            snapshot.SetCoverage("status", "complete");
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
