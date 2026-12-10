namespace Faber.Tests;

public sealed class CurrentPrinterTests
{
    [Fact]
    public void AReusedAliasCannotRedirectACredentialRead()
    {
        var home = Directory.CreateTempSubdirectory("faber-selected-");
        try
        {
            var registry = ManagedDrivers.Registry(home.FullName);
            registry.Add("bench", "moonraker", "lan", "one.local", null, "old-test-key");
            var current = new CurrentPrinter(registry, ManagedDrivers.BuiltIn);
            current.Bind(registry.Get("bench"), "moonraker/lan");
            Assert.Equal("one.local", current.GetTarget("moonraker/lan").Connection.Host);
            registry.Remove("bench");
            registry.Add("bench", "moonraker", "lan", "two.local", null, "new-test-key");
            Assert.Throws<InvalidOperationException>(() => current.ReadCredential("moonraker/lan"));
            Assert.Throws<ArgumentException>(() => current.ReadCredential("bambu/lan"));
        }
        finally { home.Delete(recursive: true); }
    }
}
