using System.IO.Compression;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuSliceTests
{
    private const string X2DProject = """{"printer_model":"Bambu Lab X2D"}""";
    private const string X2DGcode = """
        ; HEADER_BLOCK_START
        ; filament: 1
        ; HEADER_BLOCK_END
        ; CONFIG_BLOCK_START
        ; printer_model = Bambu Lab X2D
        ; filament_type = PETG
        ; filament_colour = #00AE42
        ; CONFIG_BLOCK_END
        G1 X1 Y1 E1
        """;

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

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void MissingAndBlankPlateModelsRequireSelectionAndUseBothX2DConfigs(string modelId)
    {
        using var file = CliPackage(modelId, X2DProject, X2DGcode);
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, null));
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 3));
        foreach (int id in new[] { 1, 2 })
        {
            var slice = BambuSlice.ReadPackage(file, id);
            Assert.Equal(id, slice.Plate);
            Assert.Equal(new(1, "PETG", "#00AE42"), Assert.Single(slice.Filaments));
        }
    }

    [Theory]
    [InlineData("X1C", X2DProject)]
    [InlineData("unknown", X2DProject)]
    [InlineData("", null)]
    [InlineData("", "{}")]
    [InlineData("", "{")]
    [InlineData("", """{"printer_model":"Bambu Lab X1 Carbon"}""")]
    [InlineData("", """{"printer_model":"X1C","printer_model":"X2D"}""")]
    public void GcodeAloneCannotOverrideOtherOrUnverifiedModels(string modelId, string? project)
    {
        using var file = CliPackage(modelId, project, X2DGcode);
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Theory]
    [InlineData("Bambu Lab X2D", "Bambu Lab A1")]
    [InlineData("Bambu Lab X2D", "")]
    [InlineData("; CONFIG_BLOCK_START", "")]
    [InlineData("; CONFIG_BLOCK_END", "")]
    [InlineData("G1 X1 Y1 E1", "; no toolpath")]
    public void ProjectAndOtherPlateCannotReplaceSelectedPlateEvidence(string original, string replacement)
    {
        using var file = CliPackage("", X2DProject, X2DGcode.Replace(original, replacement, StringComparison.Ordinal));
        Assert.Equal(1, BambuSlice.ReadPackage(file, 1).Plate);
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Theory]
    [InlineData("; filament: 1", "; filament: 2")]
    [InlineData("; filament: 1", "; filament: 1,1")]
    [InlineData("; filament: 1", "; filament: 1,2")]
    [InlineData("; filament: 1", "; filament: ")]
    [InlineData("; filament_type = PETG", "")]
    [InlineData("PETG", "PLA")]
    [InlineData("; filament_colour = #00AE42", "")]
    [InlineData("#00AE42", "#00AE4200")]
    public void BlankModelRequiresMatchingUsedFilaments(string original, string replacement)
    {
        using var file = CliPackage("", X2DProject, X2DGcode.Replace(original, replacement, StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("""<filament id="1" type="PETG"/>""")]
    [InlineData("""<filament id="1" color="#00AE42"/>""")]
    [InlineData("""<filament id="1" type="PETG" color="#00AE42"/><filament id="2" type="PETG" color="#00AE42"/>""")]
    [InlineData("""<filament id="1" type="PETG" color="#00AE42"/><filament id="1" type="PETG" color="#00AE42"/>""")]
    public void BlankModelRejectsIncompleteOrAmbiguousSliceFilaments(string filaments)
    {
        using var file = CliPackage("", X2DProject, X2DGcode, filaments);
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Fact]
    public void BlankModelMatchesFilamentsByIdAndNormalizedColor()
    {
        const string filaments = """
            <filament id="2" type="PLA" color="#00000000"/>
            <filament id="1" type="PETG" color="00ae42ff"/>
            """;
        var gcode = X2DGcode.Replace("filament: 1", "filament: 1,2", StringComparison.Ordinal)
            .Replace("PETG", "PETG;PLA", StringComparison.Ordinal)
            .Replace("#00AE42", "#00AE42;#00000000", StringComparison.Ordinal);
        using var file = CliPackage("", X2DProject, gcode, filaments);
        var slice = BambuSlice.ReadPackage(file, 2);
        Assert.Equal([new SliceFilament(2, "PLA", "#00000000"), new(1, "PETG", "00ae42ff")], slice.Filaments);
    }

    private const string SupportFilaments = """
        <filament id="2" type="PLA-S" tray_info_idx="GFS05" color="#ABCDEF40"/>
        <filament id="4" type="PLA" tray_info_idx="TEST4" color="#123456" used_for_support="true"/>
        """;
    private const string SupportGcode = """
        ; HEADER_BLOCK_START
        ; filament: 4,2
        ; HEADER_BLOCK_END
        ; CONFIG_BLOCK_START
        ; printer_model = X2D
        ; filament_type = ABS;PLA;ABS;PLA
        ; filament_colour = #445566;#abcdef40;#445566;#123456
        ; filament_is_support = 0,1,0,0
        ; filament_ids = TEST1;GFS05;TEST3;TEST4
        ; CONFIG_BLOCK_END
        G1 X1 E1
        """;

    [Theory]
    [InlineData("N6")]
    [InlineData("")]
    public void DedicatedSupportUsesFilamentIdAcrossSparseReorderedLists(string model)
    {
        using var file = CliPackage(model, X2DProject, SupportGcode, SupportFilaments);
        var slice = BambuSlice.ReadPackage(file, 2);
        Assert.Equal([new SliceFilament(2, "PLA-S", "#ABCDEF40"), new(4, "PLA", "#123456")], slice.Filaments);
    }

    [Theory]
    [InlineData("; filament_is_support = 0,1,0,0", "")]
    [InlineData("; filament_is_support = 0,1,0,0", "; used_for_support = 0,1,0,0")]
    [InlineData("0,1,0,0", "0,1,0,0\n; filament_is_support = 0,1,0,0")]
    [InlineData("0,1,0,0", "0,1,0,0\n; filament_is_support = 0,0,0,0")]
    [InlineData("0,1,0,0", "0,1,0,0\n;filament_is_support=0,0,0,0")]
    [InlineData("0,1,0,0", "0,1,0,0\n; filament_is_support =")]
    [InlineData("0,1,0,0", "0,0,0,0")]
    [InlineData("0,1,0,0", "0,0,0,1")]
    [InlineData("0,1,0,0", "0,1,0,1")]
    [InlineData("0,1,0,0", "0,1;0,0")]
    [InlineData("0,1,0,0", "0,1")]
    [InlineData("0,1,0,0", "0,1,0,0,0")]
    [InlineData("0,1,0,0", "0,true,0,0")]
    [InlineData("0,1,0,0", "0,01,0,0")]
    [InlineData("0,1,0,0", "0,1,,0")]
    [InlineData("0,1,0,0", "0,1,2,0")]
    [InlineData("; filament_ids = TEST1;GFS05;TEST3;TEST4", "")]
    [InlineData("GFS05", "OTHER")]
    [InlineData("GFS05", "")]
    [InlineData("TEST1;GFS05", "GFS05;TEST1")]
    [InlineData("GFS05;TEST3;TEST4", "GFS05")]
    [InlineData("TEST4", "TEST4\n; filament_ids = TEST1;GFS05;TEST3;TEST4")]
    [InlineData("TEST4", "OTHER")]
    [InlineData("TEST4", "TEST4\n; filament_ids=TEST1;OTHER;TEST3;TEST4")]
    [InlineData("filament: 4,2", "filament: 4,2\n; filament: 2")]
    [InlineData("filament: 4,2", "filament: 4,1")]
    [InlineData("filament: 4,2", "filament: 2,2")]
    [InlineData("ABS;PLA;", "ABS;PETG;")]
    [InlineData("#123456", "#123456;#789ABC")]
    [InlineData("#abcdef40", "#abcdef")]
    [InlineData("#abcdef40", "#abcdef41")]
    [InlineData("#abcdef40", "#12345640")]
    [InlineData("X2D", "X1C")]
    public void DedicatedSupportRejectsUnverifiedGcode(string original, string replacement)
    {
        var code = SupportGcode.Replace(original, replacement, StringComparison.Ordinal);
        using var file = CliPackage("N6", null, code, SupportFilaments);
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Theory]
    [InlineData("tray_info_idx=\"GFS05\"", "")]
    [InlineData("GFS05", "OTHER")]
    [InlineData("id=\"2\"", "id=\"4\"")]
    [InlineData("id=\"2\"", "")]
    [InlineData("PLA-S", "PETG")]
    public void DedicatedSupportRejectsUnverifiedManifest(string original, string replacement)
    {
        using var file = CliPackage("N6", null, SupportGcode, SupportFilaments.Replace(original, replacement, StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Fact]
    public void MatchingUnrecognizedModelsDoNotAuthorizeTheAlias()
    {
        var code = SupportGcode.Replace("GFS05", "TEST2", StringComparison.Ordinal);
        var manifest = SupportFilaments.Replace("GFS05", "TEST2", StringComparison.Ordinal);
        using var file = CliPackage("N6", null, code, manifest);
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(file, 2));
    }

    [Fact]
    public void SupportUsageAloneDoesNotChangeOrdinaryPla()
    {
        var code = X2DGcode.Replace("PETG", "PLA", StringComparison.Ordinal);
        const string filament = """<filament id="1" type="PLA" color="#00AE42" used_for_support="true"/>""";
        using var ordinary = CliPackage("N6", null, code, filament);
        var slice = BambuSlice.ReadPackage(ordinary, 2);
        Assert.Equal("PLA", Assert.Single(slice.Filaments).Material);
        var slots = new Dictionary<string, FilamentSlot>(StringComparer.Ordinal) { ["ams-0/slot-0"] = new(true, "PLA-S", "00AE42FF") };
        Assert.Throws<InvalidOperationException>(() => slice.Map([new("1", "ams-0/slot-0")], slots, true));
        using var dedicated = CliPackage("N6", null, code, filament.Replace("PLA", "PLA-S", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(dedicated, 2));
    }

    [Fact]
    public void BareGcodeCannotEstablishTheManifestSupportAlias()
    {
        using var code = new MemoryStream(Encoding.UTF8.GetBytes(SupportGcode));
        Assert.All(BambuSlice.ReadGcode(code).Filaments, filament => Assert.Equal("PLA", filament.Material));
    }

    private static MemoryStream CliPackage(string modelId, string? project, string secondGcode,
        string filaments = """<filament id="1" type="PETG" color="#00AE42"/>""")
    {
        var file = new MemoryStream();
        using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        Add(zip, "Metadata/slice_info.config", $"""
            <config>
              <plate><metadata key="index" value="1"/>
                <filament id="1" type="PETG" color="#00AE42"/></plate>
              <plate><metadata key="index" value="2"/><metadata key="printer_model_id" value="{modelId}"/>
                {filaments}</plate>
            </config>
            """);
        if (project is not null) Add(zip, "Metadata/project_settings.config", project);
        Add(zip, "Metadata/plate_1.gcode", X2DGcode);
        Add(zip, "Metadata/plate_2.gcode", secondGcode);
        return file;
    }

    private static void Add(ZipArchive zip, string path, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
