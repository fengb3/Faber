using System.IO.Compression;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuSliceTests
{
    [Theory]
    [InlineData("PETG", "#00AA11", "PETG", "00AA11FF", true, false, true)]
    [InlineData("PETG", "#00AA11", "PETG", "00BB11FF", true, false, false)]
    [InlineData("PETG", "#00AA11", "PETG", "00BB11FF", true, true, true)]
    [InlineData("PETG", "#00AA11", "PLA", "00AA11FF", true, true, false)]
    [InlineData("PETG", "#00AA11", null, "00AA11FF", true, true, false)]
    [InlineData("PETG", null, "PETG", "00AA11FF", true, true, false)]
    [InlineData("PETG", "#00AA11", "PETG", "unknown", true, true, false)]
    [InlineData("PETG", "#00AA11", "PETG", "00AA11FF", false, true, false)]
    [InlineData("PETG", "#00AA11", "PETG", "00AA11FF", null, true, false)]
    public void OnlyKnownColorMismatchCanBeRelaxed(string material, string? color, string? loaded, string? actual,
        bool? occupied, bool relax, bool allowed)
    {
        var slice = new BambuSlice(2, [new(3, material, color)]);
        var slots = new Dictionary<string, FilamentSlot>(StringComparer.Ordinal) { ["ams-1/slot-2"] = new(occupied, loaded, actual) };
        int[] Map() => slice.Map([new("3", "ams-1/slot-2")], slots, relax);
        if (allowed) Assert.Equal([-1, -1, 6], Map());
        else Assert.Throws<InvalidOperationException>(Map);
    }

    [Fact]
    public void BareGcodeUsesOnlyExplicitFilamentsOfSelectedSlice()
    {
        using var file = new MemoryStream("""
            ; HEADER_BLOCK_START
            ; filament: 2
            ; HEADER_BLOCK_END
            ; CONFIG_BLOCK_START
            ; filament_type = PLA;PETG
            ; filament_colour = #112233;#0044AA
            ; printer_model = Bambu Lab X2D
            ; CONFIG_BLOCK_END
            G1 X1 Y1 E1
            """u8.ToArray());
        var slice = BambuSlice.ReadGcode(file);
        Assert.Equal(new(2, "PETG", "#0044AA"), Assert.Single(slice.Filaments));
        Assert.Throws<InvalidOperationException>(() => slice.Map([], new Dictionary<string, FilamentSlot>(StringComparer.Ordinal), false));
    }

    [Fact]
    public void MultiPlateRequiresSelectionEvenWhenOtherPlateIsUnsliced()
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "Metadata/slice_info.config", """
                <config><plate><metadata key="index" value="2"/><metadata key="printer_model_id" value="N6"/>
                <filament id="3" type="PLA" color="#112233"/></plate></config>
                """);
            Add(zip, "Metadata/model_settings.config", """
                <config><plate><metadata key="plater_id" value="1"/></plate><plate><metadata key="plater_id" value="2"/></plate></config>
                """);
            Add(zip, "Metadata/plate_2.gcode", "G1 X1 E1");
        }
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, null));
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 1));
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 3));
        Assert.Equal(new(3, "PLA", "#112233"), Assert.Single(BambuSlice.ReadPackage(file, 2).Filaments));
    }

    private static void Add(ZipArchive zip, string path, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
