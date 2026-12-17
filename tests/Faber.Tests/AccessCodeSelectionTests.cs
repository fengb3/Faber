using System.Globalization;
using System.Text.Json;
using Faber.Credentials;
using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[CollectionDefinition("Access code environment", DisableParallelization = true)]
public sealed class AccessCodeEnvironmentCollection;

[Collection("Access code environment")]
public sealed class AccessCodeSelectionTests : IDisposable
{
    private const string Variable = "FABER_BAMBU_ACCESS_CODE";
    private readonly string? original = Environment.GetEnvironmentVariable(Variable);
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-code-selection-");
    private static readonly PrinterAccessCodeInput AccessCodes = ManagedDrivers.BuiltIn.Resolve("bambu", "lan").AccessCodeInput!;

    [Fact]
    public void StatusPrefersTheSelectedPrinterAndFallsBackToTheProcessEnvironment()
    {
        Environment.SetEnvironmentVariable(Variable, "temporary-test-code");
        var registry = ManagedDrivers.Registry(home.FullName);
        var first = registry.Add("first", "bambu", "lan", "first.local", "FIRST", "first-test-code");
        var second = registry.Add("second", "bambu", "lan", "second.local", "SECOND", "second-test-code");
        var third = registry.Add("third", "bambu", "lan", "third.local", "THIRD");

        Assert.Equal("first-test-code", AccessCodes.ReadForStatus(registry.GetSavedAccessCode(first)));
        Assert.Equal("second-test-code", AccessCodes.ReadForStatus(registry.GetSavedAccessCode(second)));
        Assert.Equal("temporary-test-code", AccessCodes.ReadForStatus(registry.GetSavedAccessCode(third)));
        Assert.Null(registry.GetSavedAccessCode(third));
    }

    [Fact]
    public void PreviouslySavedRegistrationCanRecoverWithAuthSetWhenItsFileIsMissing()
    {
        File.WriteAllText(Path.Combine(home.FullName, "printers.json"), """
            [{"id":"de210e0e-b0dc-49b2-9f08-a3ceb32741c1","name":"old","driver":"bambu","via":"lan","host":"old.local","deviceId":"FIRST","hasSavedAccessCode":true}]
            """);
        var registry = ManagedDrivers.Registry(home.FullName);
        var printer = registry.Get("old");
        Environment.SetEnvironmentVariable(Variable, null);
        var error = Assert.Throws<InvalidOperationException>(() => AccessCodes.ReadForStatus(registry.GetSavedAccessCode(printer)));
        Assert.Contains("printer auth set", error.Message);
        Assert.Contains(Variable, error.Message);

        Environment.SetEnvironmentVariable(Variable, "temporary-test-code");
        Assert.Equal("temporary-test-code", AccessCodes.ReadForStatus(registry.GetSavedAccessCode(printer)));
        Assert.False(File.Exists(Path.Combine(home.FullName, "credentials.json")));
        var repaired = registry.SetAccessCode(printer, "restored-test-code");
        Assert.NotEqual(printer.ConnectionRevision, repaired.ConnectionRevision);
        var reopened = ManagedDrivers.Registry(home.FullName);
        Assert.Equal("restored-test-code", AccessCodes.ReadForStatus(reopened.GetSavedAccessCode(repaired)));
    }

    [Fact]
    public void StatusReportsCorruptCredentialsEvenWhenTheEnvironmentProvidesACode()
    {
        Environment.SetEnvironmentVariable(Variable, "temporary-test-code");
        var registry = ManagedDrivers.Registry(home.FullName);
        var printer = registry.Add("first", "bambu", "lan", "first.local", "FIRST", "first-test-code");
        File.WriteAllText(Path.Combine(home.FullName, "credentials.json"), "{");

        var error = Assert.Throws<InvalidOperationException>(() => AccessCodes.ReadForStatus(registry.GetSavedAccessCode(printer)));
        Assert.Contains("credentials.json", error.Message);
    }

    [Fact]
    public async Task StandaloneBambuDriverRequiresACredentialFromTheCaller()
    {
        Environment.SetEnvironmentVariable(Variable, "cli-only-test-code");
        var driver = new BambuLanDriver(new FixedPrinter());
        await Assert.ThrowsAsync<InvalidOperationException>(() => driver.ReadAsync(new(["status"]), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StatusReadsLegacyRegistrationAndKeepsTheJsonContract(bool hasSavedCode)
    {
        const string code = "legacy-test-code";
        const string serial = "LEGACY123";
        const string registration = """
            [{"id":"de210e0e-b0dc-49b2-9f08-a3ceb32741c1","name":"old","driver":"BAMBU","via":"LAN","host":"127.0.0.1","deviceId":"LEGACY123","hasSavedAccessCode":true}]
            """;
        string registryPath = Path.Combine(home.FullName, "printers.json");
        await File.WriteAllTextAsync(registryPath, registration);
        var credentials = new PrinterCredentialStore(home.FullName);
        if (hasSavedCode)
            credentials.Write(Guid.Parse("de210e0e-b0dc-49b2-9f08-a3ceb32741c1"), code);
        Environment.SetEnvironmentVariable(Variable, hasSavedCode ? "wrong-fallback-code" : code);

        await using var broker = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { "bambu/lan" }));
        builder.Services.AddScoped(sp => new PrinterRegistry(home.FullName, credentials, sp.GetRequiredService<PrinterDrivers>()));
        builder.Services.AddKeyedScoped<IPrinterDriver>("bambu/lan", (sp, _) =>
            new BambuLanDriver(sp.GetRequiredService<CurrentPrinter>(), (host, deviceId, accessCode, sections, token) =>
                BambuLanReader.ReadObservationAsync(host, deviceId, accessCode, broker.Port, [broker.Root], sections, token, TimeSpan.FromSeconds(8))));
        await using var app = PrinterApplication.Build(builder);

        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var previousOutput = Console.Out;
        Console.SetOut(output);
        try
        {
            var startedAt = DateTimeOffset.UtcNow;
            var command = app.RunAsync(["printer", "status", "--printerName", "old", "--output", "json"]);
            var completed = await Task.WhenAny(command, broker.Request.Task).WaitAsync(deadline.Token);
            if (completed == command)
                Assert.Fail($"The command exited before requesting status, with code {await command}.");

            await broker.ReportAsync("""
                {"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","subtask_name":"bracket","mc_percent":27,"layer_num":17,"total_layer_num":63,"mc_remaining_time":35,"nozzle_temper":217.5}}
                """, deadline.Token);
            Assert.Equal(0, await command.WaitAsync(deadline.Token));

            using var actual = JsonDocument.Parse(output.ToString());
            string observedAt = actual.RootElement.GetProperty("observedAt").GetString()!;
            Assert.InRange(DateTimeOffset.ParseExact(observedAt, "O", CultureInfo.InvariantCulture), startedAt, DateTimeOffset.UtcNow);
            using var expected = JsonDocument.Parse($$"""
                {"printerName":"old","source":"lan","observedAt":"{{observedAt}}","state":"RUNNING","jobName":"bracket","progressPercent":27,"layer":17,"totalLayers":63,"remainingMinutes":35,"nozzleCelsius":217.5,"bedCelsius":null,"jobId":null,"deviceTaskId":null}
                """);
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), output.ToString());
            Assert.Equal(registration, await File.ReadAllTextAsync(registryPath));
        }
        finally
        {
            Console.SetOut(previousOutput);
        }
    }

    [Fact]
    public async Task AnotherDriverDoesNotReceiveTheBambuAccessCode()
    {
        Environment.SetEnvironmentVariable(Variable, "bambu-only-test-code");
        var drivers = ManagedDrivers.Create(("test/lan", new TestDriver()));
        var registry = new PrinterRegistry(home.FullName, null, drivers);
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { "test/lan" }));
        builder.Services.AddKeyedSingleton<IPrinterDriver>("test/lan", new TestDriver());
        await using var app = PrinterApplication.Build(builder);

        await using var scope = app.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PrinterCommandHost>()
            .RegisterAsync("test/lan", "other", new("other.local"), false, default);
        var registered = registry.Get("other");
        Assert.False(registered.HasSavedAccessCode);
        Assert.Null(registry.GetSavedAccessCode(registered));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(["printer", "auth", "set", "--printerName", "other"]));
        Assert.Null(registry.GetSavedAccessCode(registered));
    }

    [Fact]
    public void DriverValidationFailureCannotReplaceTheRegistry()
    {
        var installed = ManagedDrivers.Create(("test/lan", new TestDriver()));
        new PrinterRegistry(home.FullName, null, installed).Add("other", "test", "lan", "other.local", null);
        string path = Path.Combine(home.FullName, "printers.json");
        string originalRegistry = File.ReadAllText(path);
        var failing = ManagedDrivers.Create(("test/lan", new TestDriver(() => throw new FileNotFoundException())));
        var registry = new PrinterRegistry(home.FullName, null, failing);

        Assert.Throws<FileNotFoundException>(() => registry.Add("bench", "test", "lan", "printer.local", null));
        Assert.Equal(originalRegistry, File.ReadAllText(path));
    }

    private sealed class TestDriver(Action? validate = null) : IPrinterDriver
    {
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection)
        {
            validate?.Invoke();
            return new(null, null);
        }
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Variable, original);
        home.Delete(recursive: true);
    }
}
