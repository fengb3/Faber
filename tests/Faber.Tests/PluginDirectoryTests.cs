using System.Text.Json;

namespace Faber.Tests;

public sealed class PluginDirectoryTests
{
    [Fact]
    public void ManualPluginDirectoryUsesOnlyExplicitHomeOrTheUserProfile()
    {
        string profile = Path.GetFullPath("fixture-profile");
        Assert.Equal(Path.Combine(profile, ".faber", "plugins"), DriverCatalog.UserPlugins(null, profile));
        Assert.Equal(Path.Combine(profile, "plugins"), DriverCatalog.UserPlugins(profile, "unused"));
        Assert.Null(DriverCatalog.UserPlugins(null, ""));
    }

    [Theory]
    [InlineData("IPrinterStatusPolicy", "foreign/lan", false)]
    [InlineData("IPrinterStatusPolicy", "fixture/lan", true)]
    [InlineData("IPrinterStorageDriver", "foreign/lan", false)]
    [InlineData("IPrinterStorageDriver", "fixture/lan", true)]
    [InlineData("IPrinterJobDriver", "foreign/lan", false)]
    [InlineData("IPrinterJobDriver", "fixture/lan", true)]
    [InlineData("IPrinterJobObjectDriver", "foreign/lan", false)]
    [InlineData("IPrinterJobObjectDriver", "fixture/lan", true)]
    [InlineData("IPrinterCameraDriver", "foreign/lan", false)]
    [InlineData("IPrinterCameraStreamDriver", "foreign/lan", false)]
    [InlineData("IPrinterWatchDriver", "foreign/lan", false)]
    [InlineData("IPrinterControlDriver", "foreign/lan", false)]
    [InlineData("IPrinterControlDriver", "fixture/lan", true)]
    [InlineData("IPrinterCameraDriver", "fixture/lan", true)]
    [InlineData("IPrinterCameraStreamDriver", "fixture/lan", true)]
    public void RejectsForeignOrDuplicateCapability(string contract, string key, bool duplicate)
    {
        var capability = $$$"""{"contractId":"Faber.Sdk::Faber.Sdk.{{{contract}}}","key":"{{{key}}}"}""";
        var extra = duplicate ? "," + capability : "";
        using var json = JsonDocument.Parse($$$"""
            [{"contractId":"Faber.Sdk::Faber.Sdk.IPrinterDriver","key":"fixture/lan"},{{{capability}}}{{{extra}}}]
            """);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal) { ["foreign/lan"] = "other" };
        Assert.Throws<InvalidOperationException>(() => DriverCatalog.IndexExports("fixture", json.RootElement, keys));
    }

    [Fact]
    public void CapabilitiesMayPrecedeTheirOwnDriver()
    {
        using var json = JsonDocument.Parse("""
            [{"contractId":"Faber.Sdk::Faber.Sdk.IPrinterCameraDriver","key":"fixture/lan"},
             {"contractId":"Faber.Sdk::Faber.Sdk.IPrinterCameraStreamDriver","key":"fixture/lan"},
             {"contractId":"Faber.Sdk::Faber.Sdk.IPrinterWatchDriver","key":"fixture/lan"},
             {"contractId":"Faber.Sdk::Faber.Sdk.IPrinterControlDriver","key":"fixture/lan"},
             {"contractId":"Faber.Sdk::Faber.Sdk.IPrinterDriver","key":"fixture/lan"}]
            """);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        DriverCatalog.IndexExports("fixture", json.RootElement, keys);
        Assert.Equal("fixture", keys["fixture/lan"]);
    }
}
