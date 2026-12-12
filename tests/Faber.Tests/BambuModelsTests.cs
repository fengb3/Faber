using Faber.Drivers.Bambu;

namespace Faber.Tests;

public sealed class BambuModelsTests
{
    [Fact]
    public void Requires_a_reported_model_for_the_shared_h2c_prefix()
    {
        Assert.Null(BambuModels.Resolve(null, "31B"));
        Assert.Equal("O1C2", BambuModels.Resolve("O1C2-V2", "31B")?.Id);
        Assert.Equal("O1C", BambuModels.Resolve("O1C", "31B")?.Id);
    }

    [Theory]
    [InlineData("3DPrinter-X1", "00W", "BL-P002")]
    [InlineData("3DPrinter-X1-Carbon", "00M", "BL-P001")]
    [InlineData("BL-P001", null, "BL-P001")]
    [InlineData("N6-V2", "ZZZ", "N6")]
    [InlineData(null, "20P", "N6")]
    public void Resolves_ids_reported_aliases_subseries_and_unique_prefixes(string? printerType, string? prefix, string id)
    {
        Assert.Equal(id, BambuModels.Resolve(printerType, prefix)?.Id);
    }

    [Theory]
    [InlineData("unknown", "20P")]
    [InlineData("N6", "31B")]
    [InlineData("O1C2", "20P")]
    [InlineData("3DPrinter-X1", "00M")]
    [InlineData(null, "ZZZ")]
    [InlineData(null, "20")]
    [InlineData(null, null)]
    public void Leaves_unknown_and_conflicting_identity_unresolved(string? printerType, string? prefix)
    {
        Assert.Null(BambuModels.Resolve(printerType, prefix));
    }

    [Fact]
    public void Keeps_an_explicitly_non_fdm_model_without_inferring_capabilities()
    {
        var model = Assert.IsType<BambuModel>(BambuModels.Resolve(null, "35F"));
        Assert.Equal("N8", model.Id);
        Assert.False(model.SupportsFdm);
        Assert.Empty(model.FanMappings);
        Assert.Null(model.Chamber.SupportsChamber);
        Assert.Null(model.Chamber.SupportsChamberTemperatureDisplay);
        Assert.Null(model.Chamber.SupportsChamberTemperatureEdit);
    }

    [Fact]
    public void Stores_x2d_and_p2s_physical_positions_separately_from_fan_purposes()
    {
        var x2d = Assert.IsType<BambuModel>(BambuModels.Resolve("N6", null));
        var p2s = Assert.IsType<BambuModel>(BambuModels.Resolve("N7", null));

        Assert.Contains(new BambuFanMapping(0, 2, null, BambuFanPosition.Left, BambuFanPurpose.Auxiliary), x2d.FanMappings);
        Assert.Contains(new BambuFanMapping(0, 2, null, BambuFanPosition.Right, BambuFanPurpose.Auxiliary), p2s.FanMappings);
        Assert.Contains(new BambuFanMapping(0, 10, -1, BambuFanPosition.Right, BambuFanPurpose.Auxiliary), x2d.FanMappings);
        Assert.Contains(new BambuFanMapping(0, 10, 1, BambuFanPosition.Right, BambuFanPurpose.Filter), x2d.FanMappings);
        Assert.Contains(new BambuFanMapping(1, 2, null, BambuFanPosition.Left, BambuFanPurpose.Heating), x2d.FanMappings);
        Assert.True(x2d.Chamber.SupportsChamber);
        Assert.Null(x2d.Chamber.SupportsChamberTemperatureDisplay);
        Assert.True(x2d.Chamber.SupportsChamberTemperatureEdit);
        Assert.False(p2s.Chamber.SupportsChamberTemperatureEdit);
    }
}
