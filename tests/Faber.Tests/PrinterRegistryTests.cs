using Faber.Credentials;
using Faber.Registry;
using Xunit;

namespace Faber.Tests;

public sealed class PrinterRegistryTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("faber-registry-");
    private PrinterRegistry Open() => ManagedDrivers.Registry(directory.FullName);
    private PrinterCredentialStore Credentials => new(directory.FullName);

    [Fact]
    public void CanRepairAnAddressRejectedByANewerDriverWithoutReusingItsCredential()
    {
        var printer = Open().Add("old", "moonraker", "lan", "old.local", null, "old-key");
        var path = Path.Combine(directory.FullName, "printers.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("old.local", "legacy://old.local"));
        var repaired = Open().SetConnection("old", "lan", "new.local", null);
        Assert.Equal("new.local", repaired.Host);
        Assert.False(repaired.HasSavedAccessCode);
        Assert.NotEqual(printer.ConnectionRevision, repaired.ConnectionRevision);
        Assert.Null(Credentials.Read(printer.Id));
    }

    [Fact]
    public void AccessCodesFollowRegistryIdentityThroughRenameAndHostChange()
    {
        var first = Open().Add("bench", "bambu", "lan", "first.local", null, "first-test-code");
        var second = Open().Add("other", "bambu", "lan", "other.local", "SECOND", "other-test-code");
        Assert.Throws<InvalidOperationException>(() => Open().Add("BENCH", "bambu", "lan", "third.local", null, "wrong-test-code"));
        Open().Rename("bench", "workshop");
        var moved = Open().SetConnection("workshop", "lan", "new.local", "FIRST");
        Assert.Equal(first.Id, moved.Id);
        Assert.Equal("first-test-code", Open().GetSavedAccessCode(moved));

        var rotated = Open().SetAccessCode("workshop", "rotated-test-code");
        Assert.True(rotated.HasSavedAccessCode);
        Assert.Equal("rotated-test-code", Open().GetSavedAccessCode(rotated));
        Assert.Equal("other-test-code", Open().GetSavedAccessCode(second));
        Assert.DoesNotContain("test-code", File.ReadAllText(Path.Combine(directory.FullName, "printers.json")));
        Open().Remove("workshop");
        Assert.Null(Credentials.Read(first.Id));
        Assert.Equal("other-test-code", Open().GetSavedAccessCode(second));
    }

    [Fact]
    public void ChangingTheMoonrakerAddressClearsOnlyThatPrintersKey()
    {
        var registry = Open();
        var klipper = registry.Add("klipper", "moonraker", "lan", "http://first.local:7125", null, "moonraker-test-key");
        var bambu = registry.Add("bambu", "bambu", "lan", "same.local", "TEST123", "bambu-test-code");

        var sameAddress = registry.SetConnection("klipper", "lan", "FIRST.local", null);
        Assert.True(sameAddress.HasSavedAccessCode);
        Assert.Equal("moonraker-test-key", registry.GetSavedAccessCode(sameAddress));
        var moved = registry.SetConnection("klipper", "lan", "http://other.local:7125", null);

        Assert.Equal(klipper.Id, moved.Id);
        Assert.False(moved.HasSavedAccessCode);
        Assert.Null(Credentials.Read(moved.Id));
        Assert.Equal("bambu-test-code", registry.GetSavedAccessCode(bambu));
    }

    [Theory]
    [InlineData("klipper.local:")]
    [InlineData("https://klipper.local:/")]
    public void MoonrakerRejectsAnExplicitButEmptyPort(string host)
    {
        var registry = Open();
        Assert.Throws<ArgumentException>(() => registry.Add("klipper", "moonraker", "lan", host, null));
        Assert.Empty(registry.List());
    }

    [Fact]
    public void ChangingAnExistingSerialInvalidatesTheCodeAndStaleSnapshots()
    {
        var initial = Open().Add("p", "bambu", "lan", "desk.local", "FIRST", "first-test-code");
        var moved = Open().SetConnection("p", "lan", "desk.local", "SECOND");
        Assert.False(moved.HasSavedAccessCode);
        Assert.Null(Credentials.Read(initial.Id));
        Assert.Null(Open().GetSavedAccessCode(moved));

        Open().SetAccessCode(moved, "second-test-code");
        Assert.Throws<InvalidOperationException>(() => Open().GetSavedAccessCode(initial));
        Assert.Throws<InvalidOperationException>(() => Open().SetAccessCode(initial, "wrong-test-code"));
        Assert.Equal("second-test-code", Open().GetSavedAccessCode(moved));
    }

    [Fact]
    public void ReusingAnAliasNeverMakesItsNewRegistrationAvailableThroughAnOldSnapshot()
    {
        var removed = Open().Add("p", "bambu", "lan", "desk.local", "FIRST", "first-test-code");
        Open().Remove("p");
        var replacement = Open().Add("p", "bambu", "lan", "desk.local", "FIRST", "second-test-code");

        Assert.Throws<InvalidOperationException>(() => Open().GetSavedAccessCode(removed));
        Assert.Throws<InvalidOperationException>(() => Open().SetAccessCode(removed, "wrong-test-code"));
        Assert.Equal("second-test-code", Open().GetSavedAccessCode(replacement));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("saved-test-code")]
    public void LookingUpCredentialsDoesNotCreateAWriterLock(string? accessCode)
    {
        var printer = Open().Add("p", "bambu", "lan", "desk.local", "FIRST", accessCode);
        string lockFile = Path.Combine(directory.FullName, "printers.lock");
        File.Delete(lockFile);

        Assert.Equal(accessCode, Open().GetSavedAccessCode(printer));
        Assert.False(File.Exists(lockFile));
    }

    [Fact]
    public void SerialChangingAwayAndBackDuringACredentialReadCannotExposeTheIntermediateCode()
    {
        var first = Open().Add("p", "bambu", "lan", "desk.local", "FIRST", "first-test-code");
        var store = new ObservedStore(Credentials, read: id =>
        {
            Open().SetConnection("p", "lan", "desk.local", "SECOND");
            Open().SetAccessCode("p", "second-test-code");
            var intermediateCode = Credentials.Read(id);
            Open().SetConnection("p", "lan", "desk.local", "FIRST");
            Open().SetAccessCode("p", "restored-test-code");
            return intermediateCode;
        });

        var reader = ManagedDrivers.Registry(directory.FullName, store);
        Assert.Throws<InvalidOperationException>(() => reader.GetSavedAccessCode(first));
        Assert.Equal("restored-test-code", Open().GetSavedAccessCode(Open().Get("p")));
    }

    [Fact]
    public void CorruptCredentialsPreventCredentialChangesAndPreserveBothFiles()
    {
        var saved = Open().Add("saved", "bambu", "lan", "desk.local", "FIRST", "first-test-code");
        string registryPath = Path.Combine(directory.FullName, "printers.json");
        string credentialPath = Path.Combine(directory.FullName, "credentials.json");
        string originalRegistry = File.ReadAllText(registryPath);
        File.WriteAllText(credentialPath, "{");

        Assert.Throws<InvalidOperationException>(() => Open().Add("failed", "bambu", "lan", "other.local", null, "failed-test-code"));
        Assert.Throws<InvalidOperationException>(() => Open().SetAccessCode(saved, "changed-test-code"));
        Assert.Throws<InvalidOperationException>(() => Open().SetConnection("saved", "lan", "new.local", "SECOND"));
        Assert.Throws<InvalidOperationException>(() => Open().Remove("saved"));
        Assert.Equal(originalRegistry, File.ReadAllText(registryPath));
        Assert.Equal("{", File.ReadAllText(credentialPath));
        Assert.Empty(directory.GetFiles("*.tmp"));
    }

    [Fact]
    public void RegistrationsFromBeforeCredentialSupportCanSaveTheirFirstCode()
    {
        File.WriteAllText(Path.Combine(directory.FullName, "printers.json"), """
            [{"id":"de210e0e-b0dc-49b2-9f08-a3ceb32741c1","name":"legacy","driver":"bambu","via":"lan","host":"old.local","deviceId":"FIRST"}]
            """);
        var legacy = Open().Get("legacy");
        Assert.False(legacy.HasSavedAccessCode);
        Assert.Null(Open().GetSavedAccessCode(legacy));
        var updated = Open().SetAccessCode(legacy, "new-test-code");
        Assert.Equal(legacy with { HasSavedAccessCode = true }, updated);
        Assert.Equal("new-test-code", Open().GetSavedAccessCode(updated));
    }

    [Fact]
    public void FailedRegistryReplacementRollsBackANewCredential()
    {
        Guid attemptedId = Guid.Empty;
        var store = new ObservedStore(Credentials, afterWrite: id =>
        {
            attemptedId = id;
            Directory.CreateDirectory(Path.Combine(directory.FullName, "printers.json"));
        });

        var registry = ManagedDrivers.Registry(directory.FullName, store);
        Assert.Throws<IOException>(() => registry.Add("bench", "bambu", "lan", "desk.local", null, "first-test-code"));
        Assert.NotEqual(Guid.Empty, attemptedId);
        Assert.Null(Credentials.Read(attemptedId));
        Assert.Empty(directory.GetFiles("*.tmp"));
    }

    [Fact]
    public void FailedMetadataUpdatePreservesACodeAlreadyInTheFile()
    {
        var printer = Open().Add("bench", "bambu", "lan", "desk.local", "FIRST");
        Credentials.Write(printer.Id, "previous-test-code");
        string metadata = Path.Combine(directory.FullName, "printers.json");
        var store = new ObservedStore(Credentials, afterWrite: _ =>
        {
            if (File.Exists(metadata))
            {
                File.Move(metadata, Path.Combine(directory.FullName, "original.json"));
                Directory.CreateDirectory(metadata);
            }
        });

        var registry = ManagedDrivers.Registry(directory.FullName, store);
        Assert.Throws<IOException>(() => registry.SetAccessCode(printer, "replacement-test-code"));
        Assert.Equal("previous-test-code", Credentials.Read(printer.Id));
    }

    [Fact]
    public void FailedRollbackIsReportedAsARegistryFailure()
    {
        var store = new ObservedStore(Credentials, afterWrite: _ =>
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "printers.json"));
            File.WriteAllText(Path.Combine(directory.FullName, "credentials.json"), "{");
        });

        var registry = ManagedDrivers.Registry(directory.FullName, store);
        var error = Assert.Throws<InvalidOperationException>(() => registry.Add("bench", "bambu", "lan", "desk.local", null, "first-test-code"));
        Assert.Contains("printers.json", error.Message);
        Assert.Contains("credentials.json", error.Message);
    }

    [Fact]
    public void IdentityAndSerialSurviveRenameAndHostChange()
    {
        var original = Open().Add("工作台", "bambu", "lan", "printer.local", "ABC123");
        Assert.NotEqual(Guid.Empty, original.Id);

        Open().Rename("工作台", "Bench");
        Assert.Throws<InvalidOperationException>(() => Open().Get("工作台"));
        var moved = Open().SetConnection("BENCH", "lan", "::1", null);
        Assert.NotEqual(original.ConnectionRevision, moved.ConnectionRevision);
        Assert.Equal(original with { Name = "Bench", Host = "::1", ConnectionRevision = moved.ConnectionRevision }, moved);
        Assert.Equal(moved, Assert.Single(Open().List("bambu")));

        var updated = Open().SetConnection("bench", "lan", "192.168.1.20", "XYZ123");
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal("XYZ123", Open().Get("bench").DeviceId);
        Assert.Equal(updated, Open().Remove("bench"));
        Assert.Empty(Open().List());
    }

    [Fact]
    public void DuplicateAliasesCannotReplaceAnotherPrinter()
    {
        var first = Open().Add("bench", "bambu", "lan", "first", null);
        var second = Open().Add("other", "bambu", "lan", "second", null);
        Assert.Throws<InvalidOperationException>(() => Open().Add("BENCH", "bambu", "lan", "third", null));
        Assert.Throws<InvalidOperationException>(() => Open().Rename("other", "BENCH"));
        Assert.Equal(first, Open().Get("BENCH"));
        Assert.Equal(second, Open().Get("other"));
    }

    [Theory]
    [InlineData(" ", "bambu", "lan", "printer.local", null)]
    [InlineData("bench", "unknown", "lan", "printer.local", null)]
    [InlineData("bench", "bambu", "cloud", "printer.local", null)]
    [InlineData("bench", "bambu", "lan", "", null)]
    [InlineData("bench", "bambu", "lan", "mqtts://printer.local", null)]
    [InlineData("bench", "bambu", "lan", "printer.local:8883", null)]
    [InlineData("bench", "bambu", "lan", "printer.local/path", null)]
    [InlineData("bench", "bambu", "lan", "printer..local", null)]
    [InlineData("bench", "bambu", "lan", "192.168.0.300", null)]
    [InlineData("bench", "bambu", "lan", "::1%5:443", null)]
    [InlineData("bench", "bambu", "lan", "::1%pass@host", null)]
    [InlineData("bench", "bambu", "lan", "printer.local", "a/b")]
    [InlineData("bench", "bambu", "lan", "printer.local", "+")]
    [InlineData("bench", "bambu", "lan", "printer.local", "#")]
    [InlineData("bench", "bambu", "lan", "printer.local", "a b")]
    [InlineData("bench", "bambu", "lan", "printer.local", "")]
    public void InvalidInputLeavesRegistryEmpty(string name, string driver, string via, string host, string? serial)
    {
        if (driver == "unknown" || via == "cloud")
            Assert.Throws<MissingPrinterDriverException>(() => Open().Add(name, driver, via, host, serial));
        else
            Assert.Throws<ArgumentException>(() => Open().Add(name, driver, via, host, serial));
        Assert.Empty(Open().List());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    public void CorruptConfigurationIsPreserved(string contents)
    {
        string file = Path.Combine(directory.FullName, "printers.json");
        File.WriteAllText(file, contents);
        Assert.Throws<InvalidOperationException>(() => Open().Add("new", "bambu", "lan", "new.local", null));
        Assert.Equal(contents, File.ReadAllText(file));
    }

    [Fact]
    public async Task ConcurrentRegistrationsKeepEveryPrinterAndCredential()
    {
        var additions = Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => Open().Add($"p{i}", "bambu", "lan", "localhost", null, $"p{i}-test-code")));
        var added = await Task.WhenAll(additions);
        Assert.Equal(added.Select(p => p.Id).Order(), Open().List().Select(p => p.Id).Order());
        foreach (var printer in added)
            Assert.Equal($"{printer.Name}-test-code", Open().GetSavedAccessCode(printer));
    }

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class ObservedStore(IPrinterCredentialStore store, Func<Guid, string?>? read = null,
        Action<Guid>? afterWrite = null) : IPrinterCredentialStore
    {
        public string? Read(Guid id) => read is null ? store.Read(id) : read(id);

        public void Write(Guid id, string accessCode)
        {
            store.Write(id, accessCode);
            afterWrite?.Invoke(id);
        }

        public void Delete(Guid id) => store.Delete(id);
    }
}
