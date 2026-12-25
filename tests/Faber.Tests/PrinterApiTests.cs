using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Access code environment")]
public sealed class PrinterApiTests : IAsyncLifetime
{
    private const string Key = "test/lan";
    private const string Variable = "FABER_TEST_SERVICE_KEY";
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-api-");
    private readonly CliApplication app;
    private readonly SuperCli.Plugins.PluginServiceScope scope;
    private readonly PrinterRegistry registry;
    private readonly PrinterSession session;
    private readonly PrinterApi api;
    private readonly RegisteredPrinter printer;
    private readonly string? previous = Environment.GetEnvironmentVariable(Variable);
    private PrintStatus status = new("idle", null, null, null, null, null, null, null);
    private Action? beforeReturn;
    private bool required;
    private string? issued;

    public PrinterApiTests()
    {
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { Key }));
        builder.Services.AddScoped(sp => new PrinterRegistry(home.FullName, null, sp.GetRequiredService<PrinterDrivers>()));
        builder.Services.AddKeyedScoped<IPrinterDriver>(Key, (sp, _) => new Reader(this, sp.GetRequiredService<CurrentPrinter>()));
        app = PrinterApplication.Build(builder);
        scope = app.CreateAsyncScope();
        registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        session = scope.ServiceProvider.GetRequiredService<PrinterSession>();
        api = new PrinterApi(registry, session, DashboardAccess.Local, CancellationToken.None);
        printer = registry.Add("bench", "test", "lan", "127.0.0.1", null);
    }

    [Theory]
    [InlineData("/", "text/html")]
    [InlineData("/dashboard.js", "text/javascript")]
    [InlineData("/dashboard.css", "text/css")]
    [InlineData("/SOURCE.md", "text/plain")]
    public async Task Dashboard_assets_are_embedded_and_public(string path, string mediaType)
    {
        foreach (string method in new[] { HttpMethods.Get, HttpMethods.Head })
        {
            var context = DashboardAccessTests.LocalRequest();
            context.Request.Method = method;
            context.Request.Path = path;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("127.0.0.1", 8787);
            using var body = new MemoryStream();
            context.Response.Body = body;
            await api.HandleAsync(context);
            Assert.Equal(200, context.Response.StatusCode);
            Assert.Equal(mediaType + "; charset=utf-8", context.Response.ContentType);
            Assert.Equal("no-store", context.Response.Headers.CacheControl);
            Assert.Contains("script-src 'self'", context.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);
            Assert.Contains("font-src http://127.0.0.1:8787/dashboard-themes/",
                context.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);
            Assert.True(context.Response.ContentLength > 0);
            Assert.Equal(method == HttpMethods.Head ? 0 : context.Response.ContentLength, body.Length);
        }
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/embed")]
    [InlineData("/sdk.js")]
    [InlineData("/dashboard-themes/catalog")]
    [InlineData("/api/v1/printers")]
    [InlineData("/api/v1/events")]
    [InlineData("/api/v1/printers/id/cameras/4/live")]
    [InlineData("/api/v1/printers/id/cameras/4/snapshot")]
    public async Task Outside_peers_cannot_bypass_the_boundary_with_legacy_credentials(string path)
    {
        var context = DashboardAccessTests.LocalRequest();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.23");
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.Headers.Authorization = "Bearer obsolete";
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        await api.HandleAsync(context);
        Assert.Equal(403, context.Response.StatusCode);
    }

    [Fact]
    public async Task Themes_and_registry_are_readable_without_credentials()
    {
        Directory.CreateDirectory(Path.Combine(home.FullName, "themes"));
        await File.WriteAllTextAsync(Path.Combine(home.FullName, "themes", "test.css"), ":root { --faber-radius: 10px }");
        var catalog = await RequestAsync("/dashboard-themes/catalog");
        Assert.Equal(200, catalog.Status);
        using var json = JsonDocument.Parse(catalog.Body);
        Assert.Equal("test", json.RootElement.GetProperty("themes")[0].GetProperty("id").GetString());
        Assert.Equal(200, (await RequestAsync("/dashboard-themes/test/theme.css")).Status);
        Assert.Equal(200, (await RequestAsync("/api/v1/printers")).Status);

        async Task<(int Status, byte[] Body)> RequestAsync(string path)
        {
            var context = DashboardAccessTests.LocalRequest();
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = path;
            using var body = new MemoryStream();
            context.Response.Body = body;
            await api.HandleAsync(context);
            return (context.Response.StatusCode, body.ToArray());
        }
    }

    [Theory]
    [InlineData("/api/v1/pair")]
    [InlineData("/clients.json")]
    [InlineData("/dashboard.js.map")]
    [InlineData("/dist/index.html")]
    public async Task Dashboard_does_not_expose_arbitrary_files(string path)
    {
        var context = DashboardAccessTests.LocalRequest();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        await api.HandleAsync(context);
        Assert.Equal(404, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_explicit_cli_queries_can_fall_back_to_environment(bool mandatory)
    {
        required = mandatory;
        Environment.SetEnvironmentVariable(Variable, "test-local");
        var probe = await api.ProbeAsync(printer, CancellationToken.None);
        Assert.True(issued is null);
        Assert.Equal(mandatory ? ProbeFailure.MissingCredential : (ProbeFailure?)null, probe.Failure);
        await StatusAsync(mandatory ? 409 : 200);
        Assert.True(issued is null);
        await session.RunAsync(printer, (target, ct) => target.Driver.ReadAsync(new(["status"]), ct), CancellationToken.None);
        Assert.True(issued == "test-local");
        var saved = registry.SetAccessCode(printer, "test-bound");
        await api.ProbeAsync(saved, CancellationToken.None);
        Assert.True(issued == "test-bound");
        issued = null;
        await StatusAsync(200);
        Assert.True(issued == "test-bound");
    }

    [Theory]
    [InlineData("endpoint", 503)]
    [InlineData("rotate", 503)]
    [InlineData("first", 503)]
    [InlineData("replace", 404)]
    [InlineData("rename", 200)]
    public async Task Http_rechecks_target_after_the_driver_returns(string change, int expected)
    {
        if (change == "rotate") registry.SetAccessCode(printer, "test-before");
        beforeReturn = () =>
        {
            switch (change)
            {
                case "endpoint":
                    registry.SetConnection("bench", "lan", "127.0.0.2", null);
                    registry.SetConnection("bench", "lan", "127.0.0.1", null);
                    break;
                case "replace":
                    registry.Remove("bench");
                    registry.Add("bench", "test", "lan", "127.0.0.1", null);
                    break;
                case "rename":
                    registry.Rename("bench", "moved");
                    break;
                default:
                    registry.SetAccessCode("bench", "test-after");
                    break;
            }
        };
        var body = await StatusAsync(expected);
        if (expected == 200) Assert.Equal("moved", body.GetProperty("printerName").GetString());
        else Assert.False(body.TryGetProperty("state", out _));
    }

    [Theory]
    [InlineData(27, null, null, true)]
    [InlineData(null, 0, null, true)]
    [InlineData(null, null, "part", true)]
    [InlineData(null, null, null, false)]
    [InlineData(null, null, " ", false)]
    public async Task Http_and_monitor_agree_on_usable_fields(int? total, int? remaining, string? job, bool valid)
    {
        status = new(null, job, null, null, total, remaining, null, null);
        await StatusAsync(valid ? 200 : 503);
        var probe = await api.ProbeAsync(printer, CancellationToken.None);
        Assert.Equal(valid ? null : (ProbeFailure?)ProbeFailure.Protocol, probe.Failure);
        Assert.Equal(total, probe.Progress?.TotalLayers);
        Assert.Equal(remaining, probe.Progress?.RemainingMinutes);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("objects")]
    [InlineData("name")]
    public async Task Probe_rejects_echoed_credentials_before_associating_a_job(string field)
    {
        const string secret = "87654321";
        var saved = registry.SetAccessCode(printer, secret);
        status = new("PRINTING", field == "name" ? secret : "part", 10, 1, 10, null, null, null,
            field == "task" ? secret : "71", true)
        {
            Job = new("running", 1, field == "objects" ? [87654321] : [], null, null)
        };
        var result = await api.ProbeAsync(saved, CancellationToken.None);
        Assert.Equal(ProbeFailure.Protocol, result.Failure);
        Assert.Null(result.Job);
        Assert.Null(registry.Get("bench").Association);
    }

    [Fact]
    public async Task Legacy_raw_state_and_filename_do_not_imply_identity_or_a_result()
    {
        status = new("FINISH", "same", 100, 1, 1, 0, null, null);
        var result = await api.ProbeAsync(printer, CancellationToken.None);
        var job = new JobMonitor().Observe(result.Job!, result.Progress!.ObservedAt);
        Assert.Equal("FINISH", job.State);
        Assert.Equal("unknown", job.Phase);
        Assert.Null(job.JobId);
        Assert.Null(job.Result);
        Assert.Null(job.SkippedObjectIds);
    }

    [Fact]
    public async Task Cancelled_probe_does_not_commit_after_waiting_for_the_registry_lock()
    {
        status = new("RUNNING", "part", 1, 1, 10, null, null, null, "71", true);
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        beforeReturn = () => ready.SetResult();
        Task<ProbeResult> probe;
        using (var writer = new FileStream(Path.Combine(home.FullName, "printers.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            probe = Task.Run(() => api.ProbeAsync(printer, stop.Token), stop.Token);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            Assert.False(probe.IsCompleted);
            await stop.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        Assert.Null(registry.Get("bench").Association);
    }

    private async Task<JsonElement> StatusAsync(int expected)
    {
        var context = DashboardAccessTests.LocalRequest();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/api/v1/printers/{printer.Id}/status";
        using var body = new MemoryStream();
        context.Response.Body = body;
        await api.HandleAsync(context);
        Assert.Equal(expected, context.Response.StatusCode);
        using var document = JsonDocument.Parse(body.ToArray());
        return document.RootElement.Clone();
    }

    private sealed class Reader(PrinterApiTests test, ICurrentPrinter current) : IPrinterDriver
    {
        public CredentialInput CredentialInput => new(Variable, "prompt", "empty", test.required ? "required" : null);
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, connection.Host);
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            test.issued = current.ReadCredential(Key);
            var snapshot = new SnapshotBuilder("2026-01-01T00:00:00.0000000+00:00");
            snapshot.SetCoverage("status", "complete");
            snapshot.Root.Add(FaberComponents.PrintStatus, test.status);
            test.beforeReturn?.Invoke();
            return Task.FromResult(snapshot.Build());
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(Variable, previous);
        await scope.DisposeAsync();
        await app.DisposeAsync();
        home.Delete(recursive: true);
    }
}
