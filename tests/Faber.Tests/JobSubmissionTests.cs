using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Printer scope output")]
public sealed class JobSubmissionTests : IDisposable
{
    private const string Key = "bambu/lan";
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-submission-");

    [Theory]
    [InlineData(false, false, "701", "json")]
    [InlineData(true, false, "701", "json")]
    [InlineData(false, true, "701", "markdown")]
    [InlineData(true, true, null, "json")]
    public async Task AcceptedReceiptSurvivesLocalFailures(bool failSave, bool failCleanup, string? deviceId, string format)
    {
        var registry = CreateRegistry();
        using var guard = failSave ? BlockRegistryWrite() : null;
        var driver = new SubmissionDriver("accepted", deviceId, failCleanup);
        var (exit, receipt, error) = await RunAsync(registry, driver, format);
        Assert.Equal(1, driver.Published);
        Assert.True(receipt.GetProperty("success").GetBoolean());
        Assert.Equal(deviceId, receipt.GetProperty("deviceTaskId").GetString());
        Assert.Equal(failSave ? null : driver.SubmissionId, registry.Get("home").Association?.JobId);
        Assert.DoesNotContain("重试", error);
        if (!failSave && !failCleanup)
        {
            Assert.Equal(0, exit);
            Assert.Equal(3, receipt.EnumerateObject().Count());
            return;
        }
        Assert.Equal(1, exit);
        Assert.Contains("已受理", error);
        Assert.Contains("核对原设备", error);
        Assert.Contains("勿重发", error);
        Assert.Equal("accepted", receipt.GetProperty("startOutcome").GetString());
        var errors = receipt.GetProperty("localErrors").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(failSave, errors.Contains("association", StringComparer.Ordinal));
        Assert.Equal(failCleanup, errors.Contains("cleanup", StringComparer.Ordinal));
        Assert.Equal(failSave, error.Contains("关联", StringComparison.Ordinal));
        Assert.Equal(failCleanup, error.Contains("清理", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("accepted", true, false)]
    [InlineData("accepted", true, true)]
    [InlineData("unknown", null, false)]
    public async Task CancellationDuringTeardownKeepsKnownOutcome(string outcome, bool? success, bool failCleanup)
    {
        using var cancellation = new CancellationTokenSource();
        var registry = CreateRegistry();
        var driver = new SubmissionDriver(outcome, "701", failCleanup) { OnCleanup = cancellation.Cancel };
        var (exit, receipt, error) = await RunAsync(registry, driver, "json", cancellation.Token);
        Assert.Equal(1, driver.Published);
        Assert.Equal(130, exit);
        Assert.Equal(success == true ? JsonValueKind.True : JsonValueKind.Null, receipt.GetProperty("success").ValueKind);
        Assert.Equal(success == true ? "701" : null, receipt.GetProperty("deviceTaskId").GetString());
        Assert.Equal(success == true ? driver.SubmissionId : null, registry.Get("home").Association?.JobId);
        Assert.Equal(outcome, receipt.GetProperty("startOutcome").GetString());
        Assert.Contains("取消", error);
        Assert.Contains("核对原设备", error);
        Assert.Contains("勿重发", error);
        Assert.DoesNotContain("重试", error);
        Assert.Equal(failCleanup, error.Contains("清理", StringComparison.Ordinal));
        if (failCleanup) Assert.Equal("cleanup", Assert.Single(receipt.GetProperty("localErrors").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData("storeUnknown", 0, "notSent", "未发送")]
    [InlineData("preflight", 0, "notSent", "未发送")]
    [InlineData("notSent", 0, "notSent", "未发送")]
    [InlineData("rejected", 1, "rejected", "拒绝")]
    [InlineData("unknown", 1, "unknown", "未知")]
    [InlineData("throw", 1, "unknown", "未知")]
    public async Task ReportsStartOutcomeWithoutRepeatingPublish(string scenario, int count, string outcome, string message)
    {
        var registry = CreateRegistry();
        var driver = new SubmissionDriver(scenario, "unconfirmed", false);
        var (exit, receipt, error) = await RunAsync(registry, driver, "json");
        Assert.Equal(count, driver.Published);
        Assert.Equal(1, exit);
        bool uncertain = outcome == "unknown" || scenario == "storeUnknown";
        Assert.Equal(uncertain ? JsonValueKind.Null : JsonValueKind.False, receipt.GetProperty("success").ValueKind);
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("deviceTaskId").ValueKind);
        Assert.Null(registry.Get("home").Association);
        Assert.Contains(message, error);
        Assert.Equal(scenario is not ("preflight" or "storeUnknown"), error.Contains("文件已存储", StringComparison.Ordinal));
        if (outcome == "unknown")
        {
            Assert.DoesNotContain("重试", error);
            Assert.Contains("核对原设备", error);
            Assert.Contains("勿重发", error);
        }
        Assert.Equal(outcome, receipt.GetProperty("startOutcome").GetString());
    }

    [Fact]
    public async Task AcceptedReceiptOmitsAnIssuedSecretInPlaceOfATaskNumber()
    {
        var registry = CreateRegistry();
        registry.SetAccessCode("home", "fake-code");
        var driver = new SubmissionDriver("accepted", "fake-code", true);
        var (exit, receipt, error) = await RunAsync(registry, driver, "json");
        Assert.Equal(1, exit);
        Assert.Equal(1, driver.Published);
        Assert.True(receipt.GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("deviceTaskId").ValueKind);
        Assert.Null(registry.Get("home").Association?.DeviceId);
        Assert.DoesNotContain("fake-code", error);
        Assert.DoesNotContain("fake-code", receipt.GetRawText());
    }

    private PrinterRegistry CreateRegistry()
    {
        var registry = ManagedDrivers.Registry(home.FullName);
        registry.Add("home", "bambu", "lan", "127.0.0.1", "20P000000000000");
        return registry;
    }

    private FileStream? BlockRegistryWrite()
    {
        // Deny atomic replacement on Windows. Unix permits renaming open files, so block writer lock creation there.
        if (OperatingSystem.IsWindows()) return File.OpenRead(Path.Combine(home.FullName, "printers.json"));
        var path = Path.Combine(home.FullName, "printers.lock");
        File.Delete(path);
        Directory.CreateDirectory(path);
        return null;
    }

    private async Task<(int Exit, JsonElement Receipt, string Error)> RunAsync(PrinterRegistry registry, SubmissionDriver driver,
        string format, CancellationToken token = default)
    {
        string path = Path.Combine(home.FullName, "fixture.gcode");
        await File.WriteAllTextAsync(path, "; fixture", token);
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { Key }));
        builder.Services.AddKeyedSingleton<IPrinterDriver>(Key, new BambuLanDriver(new FixedPrinter()));
        builder.Services.AddKeyedSingleton<IPrinterStorageDriver>(Key, driver);
        builder.Services.AddKeyedScoped<IPrinterJobDriver>(Key, (sp, _) =>
        {
            if (registry.Get("home").HasSavedAccessCode)
                Assert.Equal("fake-code", sp.GetRequiredService<CurrentPrinter>().ReadCredential(Key));
            return driver;
        });
        await using var app = PrinterApplication.Build(builder);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        int exit;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            if (token.CanBeCanceled)
            {
                await using var scope = app.CreateAsyncScope();
                exit = await scope.ServiceProvider.GetRequiredService<JobCommands>().Send("home", path, token, print: true);
            }
            else
                exit = await app.RunAsync(["job", "send", "--printerName", "home", "--file", path, "--print", "--output", format]);
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
        Assert.DoesNotContain("private-detail", error.ToString());
        string json = output.ToString().Trim();
        if (format == "markdown")
        {
            Assert.StartsWith("```json\n", json, StringComparison.Ordinal);
            Assert.EndsWith("\n```", json, StringComparison.Ordinal);
            json = json[8..^4];
        }
        using var result = JsonDocument.Parse(json);
        Assert.StartsWith("job-", driver.SubmissionId, StringComparison.Ordinal);
        Assert.Equal(driver.SubmissionId, result.RootElement.GetProperty("jobId").GetString());
        return (exit, result.RootElement.Clone(), error.ToString());
    }

    private sealed class SubmissionDriver(string scenario, string? deviceId, bool failCleanup)
        : IPrinterStorageDriver, IPrinterJobDriver, IAsyncDisposable
    {
        public int Published { get; private set; }
        public string? SubmissionId { get; private set; }
        public Action? OnCleanup { get; init; }

        public Task<PrinterStorage> GetStorageAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new PrinterStorage("usb", [new("usb", "USB", true, [".gcode"], [".gcode"], null)]));

        public Task<StoredPrintFile> StoreAsync(StorageRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new StoredPrintFile(request.Name, false, scenario == "storeUnknown" ? "unknown" : "stored"));

        public Task<PrintOption[]> GetOptionsAsync(CancellationToken cancellationToken) => Task.FromResult(Array.Empty<PrintOption>());

        public Task ValidateAsync(PrintRequest request, CancellationToken cancellationToken)
        {
            SubmissionId = request.SubmissionId;
            if (scenario == "preflight") throw new InvalidOperationException("预检不通过。");
            return Task.CompletedTask;
        }

        public Task<JobResult> StartAsync(PrintRequest request, StoredPrintFile stored, CancellationToken cancellationToken)
        {
            if (scenario != "notSent") Published++;
            if (scenario == "throw") throw new IOException("连接中断，请重试。");
            return Task.FromResult(new JobResult(scenario, "模拟回执。", deviceId));
        }

        public Task<JobResult> ControlAsync(string action, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            OnCleanup?.Invoke();
            return failCleanup ? throw new IOException("private-detail") : ValueTask.CompletedTask;
        }
    }

    public void Dispose() => home.Delete(recursive: true);
}
