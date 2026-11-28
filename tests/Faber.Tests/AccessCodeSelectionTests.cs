using Faber.Registry;

namespace Faber.Tests;

[CollectionDefinition("Access code environment", DisableParallelization = true)]
public sealed class AccessCodeEnvironmentCollection;

[Collection("Access code environment")]
public sealed class AccessCodeSelectionTests : IDisposable
{
    private const string Variable = "FABER_BAMBU_ACCESS_CODE";
    private readonly string? original = Environment.GetEnvironmentVariable(Variable);
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-code-selection-");

    [Fact]
    public void StatusPrefersTheSelectedPrinterAndFallsBackToTheProcessEnvironment()
    {
        Environment.SetEnvironmentVariable(Variable, "temporary-test-code");
        var registry = new PrinterRegistry(home.FullName);
        var first = registry.Add("first", "bambu", "lan", "first.local", "FIRST", "first-test-code");
        var second = registry.Add("second", "bambu", "lan", "second.local", "SECOND", "second-test-code");
        var third = registry.Add("third", "bambu", "lan", "third.local", "THIRD");

        Assert.Equal("first-test-code", LanAccessCode.ForStatus(registry, first));
        Assert.Equal("second-test-code", LanAccessCode.ForStatus(registry, second));
        Assert.Equal("temporary-test-code", LanAccessCode.ForStatus(registry, third));
        Assert.Null(registry.GetSavedAccessCode(third));
    }

    [Fact]
    public void PreviouslySavedRegistrationCanRecoverWithAuthSetWhenItsFileIsMissing()
    {
        File.WriteAllText(Path.Combine(home.FullName, "printers.json"), """
            [{"id":"de210e0e-b0dc-49b2-9f08-a3ceb32741c1","name":"old","driver":"bambu","via":"lan","host":"old.local","deviceId":"FIRST","hasSavedAccessCode":true}]
            """);
        var registry = new PrinterRegistry(home.FullName);
        var printer = registry.Get("old");
        Environment.SetEnvironmentVariable(Variable, null);
        var error = Assert.Throws<InvalidOperationException>(() => LanAccessCode.ForStatus(registry, printer));
        Assert.Contains("printer auth set", error.Message);
        Assert.Contains(Variable, error.Message);

        Environment.SetEnvironmentVariable(Variable, "temporary-test-code");
        Assert.Equal("temporary-test-code", LanAccessCode.ForStatus(registry, printer));
        Assert.False(File.Exists(Path.Combine(home.FullName, "credentials.json")));
        Assert.Equal(printer, registry.SetAccessCode(printer, "restored-test-code"));
        Assert.Equal("restored-test-code", LanAccessCode.ForStatus(new PrinterRegistry(home.FullName), printer));
    }

    [Fact]
    public void StatusReportsCorruptCredentialsEvenWhenTheEnvironmentProvidesACode()
    {
        Environment.SetEnvironmentVariable(Variable, "temporary-test-code");
        var registry = new PrinterRegistry(home.FullName);
        var printer = registry.Add("first", "bambu", "lan", "first.local", "FIRST", "first-test-code");
        File.WriteAllText(Path.Combine(home.FullName, "credentials.json"), "{");

        var error = Assert.Throws<InvalidOperationException>(() => LanAccessCode.ForStatus(registry, printer));
        Assert.Contains("credentials.json", error.Message);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Variable, original);
        home.Delete(recursive: true);
    }
}
