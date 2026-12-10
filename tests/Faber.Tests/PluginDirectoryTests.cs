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
}
