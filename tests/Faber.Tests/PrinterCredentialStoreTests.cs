using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Faber.Credentials;

namespace Faber.Tests;

public sealed class PrinterCredentialStoreTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("faber-credentials-");
    private string FilePath => Path.Combine(directory.FullName, "credentials.json");
    private PrinterCredentialStore Open() => new(directory.FullName);

    [Fact]
    public void IndependentInstancesReadAndUpdateRawCodesByPrinterId()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reader = Open();
        Open().Write(first, "initial-test-code");
        Open().Write(second, "other-test-code");
        Open().Write(first, "  quoted \"test\" code  ");

        Assert.Equal("  quoted \"test\" code  ", reader.Read(first));
        using (var json = JsonDocument.Parse(File.ReadAllBytes(FilePath)))
        {
            Assert.Equal("  quoted \"test\" code  ", json.RootElement.GetProperty(first.ToString("N")).GetString());
            Assert.Equal("other-test-code", json.RootElement.GetProperty(second.ToString("N")).GetString());
        }

        Open().Delete(first);
        Open().Delete(first);
        Assert.Null(reader.Read(first));
        Assert.Equal("other-test-code", reader.Read(second));
        using var remaining = JsonDocument.Parse(File.ReadAllBytes(FilePath));
        Assert.Equal(second.ToString("N"), Assert.Single(remaining.RootElement.EnumerateObject()).Name);
    }

    [Fact]
    public void MissingStoreIsEmptyAndReadAndDeleteDoNotCreateIt()
    {
        var missingDirectory = Path.Combine(directory.FullName, "new");
        var store = new PrinterCredentialStore(missingDirectory);
        var id = Guid.NewGuid();

        Assert.Null(store.Read(id));
        store.Delete(id);
        Assert.False(Directory.Exists(missingDirectory));
        store.Write(id, "first-code");
        Assert.Equal("first-code", store.Read(id));
    }

    [Fact]
    public void InvalidInputCannotCreateAnUnreadableStore()
    {
        Assert.Throws<ArgumentException>(() => Open().Write(Guid.Empty, "test-code"));
        Assert.Throws<ArgumentException>(() => Open().Write(Guid.NewGuid(), "   "));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void UnreadableCredentialFileIsReportedInsteadOfTreatingTheCodeAsMissing()
    {
        Directory.CreateDirectory(FilePath);
        var error = Assert.Throws<InvalidOperationException>(() => Open().Read(Guid.NewGuid()));
        Assert.Contains("credentials.json", error.Message);
    }

    [Fact]
    public void UpdatingWhileAReaderHoldsTheFilePreservesItsSnapshot()
    {
        var id = Guid.NewGuid();
        Open().Write(id, "first-code");
        using (var oldFile = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (OperatingSystem.IsWindows())
            {
                // This reader denies deletion, so a failed replacement must leave the file intact.
                Assert.Throws<InvalidOperationException>(() => Open().Write(id, "replacement-code"));
                Assert.Equal("first-code", Open().Read(id));
                Assert.Single(directory.EnumerateFiles());
            }
            else
            {
                Open().Write(id, "replacement-code");
                Assert.Equal("replacement-code", Open().Read(id));
            }

            using var oldSnapshot = JsonDocument.Parse(oldFile);
            Assert.Equal("first-code", oldSnapshot.RootElement.GetProperty(id.ToString("N")).GetString());
        }

        Open().Write(id, "replacement-code");
        Assert.Equal("replacement-code", Open().Read(id));
        Assert.Single(directory.EnumerateFiles());
    }

    [Fact]
    public void NewAndReplacedCredentialFilesGrantAccessOnlyToTheCurrentUser()
    {
        var id = Guid.NewGuid();
        foreach (var code in new[] { "first-code", "replacement-code" })
        {
            Open().Write(id, code);
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var acl = new FileInfo(FilePath).GetAccessControl();
                Assert.True(acl.AreAccessRulesProtected);
                var rule = Assert.Single(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
                Assert.Equal(identity.User, rule.IdentityReference);
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
            }
            else
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
            }
        }
    }

    [Theory]
    [InlineData("""{"sensitive-fixture":""")]
    [InlineData("""[]""")]
    [InlineData("""{"sensitive-fixture":"old-code"}""")]
    [InlineData("""{"00000000000000000000000000000000":"sensitive-fixture"}""")]
    [InlineData("""{"$id":12}""")]
    [InlineData("""{"$id":null}""")]
    [InlineData("""{"$id":"  "}""")]
    [InlineData("""{"$id":"sensitive-fixture","$id":"duplicate"}""")]
    [InlineData("""{"$id":"sensitive-fixture","$upper":"duplicate"}""")]
    public void CorruptFileIsReportedWithoutDisclosingOrReplacingItsContents(string fixture)
    {
        var id = Guid.Parse("12345678-9abc-def0-1234-56789abcdef0");
        var contents = fixture.Replace("$id", id.ToString("N")).Replace("$upper", id.ToString("N").ToUpperInvariant());
        File.WriteAllText(FilePath, contents);
        var store = Open();
        foreach (var operation in new Action[] { () => store.Read(id), () => store.Write(id, "new-code"), () => store.Delete(id) })
        {
            var error = Assert.Throws<InvalidOperationException>(operation);
            Assert.DoesNotContain("sensitive-fixture", error.ToString());
            Assert.DoesNotContain("new-code", error.ToString());
            Assert.Equal(contents, File.ReadAllText(FilePath));
        }
    }

    public void Dispose() => directory.Delete(recursive: true);
}
