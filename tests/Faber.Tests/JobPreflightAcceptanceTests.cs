using System.Buffers;
using System.IO.Compression;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class JobPreflightAcceptanceTests
{
    private const string Report = """
        {"print":{"command":"push_status","msg":0,"gcode_state":"FINISH","ipcam":{"timelapse":"disable"},"home_flag":256,
        "device":{"nozzle":{"exist":3,"info":[{"id":0,"type":"HS00","diameter":0.4},{"id":1,"type":"HS01","diameter":0.4}]},
        "extruder":{"info":[{"id":0,"hnow":0,"info":8},{"id":1,"hnow":1,"info":8}]}},
        "ams":{"ams_exist_bits":"11","tray_exist_bits":"10003","ams":[
          {"id":"0","tray":[{"id":"0","tray_type":"PETG","tray_color":"00000000"},
                            {"id":"1","tray_type":"PETG","tray_color":"875718FF"}]},
          {"id":"128","tray":[{"id":"0","tray_type":"PLA-S","tray_color":"00000000"}]}]}}}
        """;

    [Theory]
    [InlineData("true", true, 1)]
    [InlineData("false", false, 0)]
    [InlineData("auto", false, 2)]
    public void SelectedPlateMapsOnlyItsTransparentFilamentsAndEncodesMergedOptions(string mode, bool level, int automatic)
    {
        var reports = ReadyPrinter();
        using var package = TwoPlates();
        Assert.Throws<InvalidOperationException>(() => BambuSlice.ReadPackage(package, null));
        var slice = BambuSlice.ReadPackage(package, 2);
        var options = JobCommands.ResolveOptions(reports.JobOptions(),
            [new("bedLeveling", "false"), new("timelapse", "true")], [new("bedLeveling", mode)]);
        var assignments = JobArgumentFilter.Settings("3=ams-128/slot-0\n1=ams-0/slot-0");
        var request = new PrintRequest(new("usb", "fixture", "two.gcode.3mf"), 2, assignments, false, options);
        var command = BambuJobs.StartCommand(reports, request, slice, "/media/usb0/two_1.gcode.3mf", "test", true);

        Assert.Equal("Metadata/plate_2.gcode", (string?)command["param"]);
        Assert.Equal("file:///media/usb0/two_1.gcode.3mf", (string?)command["url"]);
        Assert.Equal([0, -1, 128], command["ams_mapping"]!.AsArray().Select(item => item!.GetValue<int>()));
        var pairs = command["ams_mapping2"]!.AsArray();
        Assert.Equal([0, 255, 128], pairs.Select(item => item!["ams_id"]!.GetValue<int>()));
        Assert.Equal([0, 255, 0], pairs.Select(item => item!["slot_id"]!.GetValue<int>()));
        Assert.Equal(level, (bool?)command["bed_leveling"]);
        Assert.Equal(automatic, (int?)command["auto_bed_leveling"]);
        Assert.True((bool?)command["timelapse"]);
    }

    [Theory]
    [InlineData("1=ams-0/slot-0")]
    [InlineData("1=ams-0/slot-0\n2=ams-0/slot-1\n3=ams-128/slot-0")]
    [InlineData("1=ams-0/slot-3\n3=ams-128/slot-0")]
    [InlineData("1=ams-128/slot-0\n3=ams-0/slot-0")]
    public void ColorOverrideCannotBypassMissingExtraUnknownOrWrongMaterialMappings(string assignments)
    {
        var reports = ReadyPrinter();
        using var package = TwoPlates();
        var request = new PrintRequest(new("usb", "fixture", "two.gcode.3mf"), 2,
            JobArgumentFilter.Settings(assignments), true, []);
        var slice = BambuSlice.ReadPackage(package, 2);
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request));
    }

    [Theory]
    [InlineData("""{"print":{"msg":1,"gcode_state":"PAUSE"}}""")]
    [InlineData("""{"print":{"msg":1,"gcode_state":"UNKNOWN"}}""")]
    [InlineData("""{"print":{"msg":1,"support_bed_leveling":1}}""")]
    [InlineData("""{"print":{"msg":1,"ams":{"tray_exist_bits":"10001"}}}""")]
    public void StateChangeBetweenPreflightAndStartBlocksDispatch(string delta)
    {
        var reports = ReadyPrinter();
        using var package = TwoPlates();
        var slice = BambuSlice.ReadPackage(package, 1);
        var request = new PrintRequest(new("usb", "fixture", "two.gcode.3mf"), 1,
            [new("2", "ams-0/slot-1")], false, [new("bedLeveling", "auto")]);
        Assert.Equal([-1, 1], reports.Prepare(slice, request));
        Merge(reports, delta);
        Assert.Throws<InvalidOperationException>(() =>
            BambuJobs.StartCommand(reports, request, slice, "/media/usb0/two.gcode.3mf", "test", true));
    }

    [Fact]
    public void TransparentAndOpaqueBlackDifferAndBareGcodeRejectsSavedPrintOptions()
    {
        using var file = new MemoryStream("""
            ; HEADER_BLOCK_START
            ; filament: 1
            ; HEADER_BLOCK_END
            ; CONFIG_BLOCK_START
            ; printer_model = Bambu Lab X2D
            ; filament_type = PETG
            ; filament_colour = #000000
            ; physical_extruder_map = 1,0
            ; nozzle_diameter = 0.4,0.4
            ; nozzle_volume_type = Standard,Standard
            ; filament_map = 1
            ; filament_nozzle_map = 0
            ; CONFIG_BLOCK_END
            G1 X1 Y1 E1
            """u8.ToArray());
        var reports = ReadyPrinter();
        var slice = BambuSlice.ReadGcode(file);
        var request = new PrintRequest(new("usb", "fixture", "one.gcode"), null,
            [new("1", "ams-0/slot-0")], true, []);
        Assert.Equal([0], reports.Prepare(slice, request));
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request with { AllowColorMismatch = false }));
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request with { Options = [new("bedLeveling", "auto")] }));
    }

    private static BambuReports ReadyPrinter()
    {
        var reports = new BambuReports("20P000000000000");
        Merge(reports, Report);
        return reports;
    }

    private static void Merge(BambuReports reports, string data) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(data)), DateTimeOffset.UtcNow, strict: true));

    private static MemoryStream TwoPlates()
    {
        var file = new MemoryStream();
        using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        using (var xml = new StreamWriter(zip.CreateEntry("Metadata/slice_info.config").Open()))
            xml.Write("""
                <config>
                  <plate><metadata key="index" value="1"/><metadata key="printer_model_id" value="N6"/>
                    <metadata key="filament_maps" value="2 1"/>
                    <filament id="2" type="PETG" color="#875718" group_id="0" nozzle_diameter="0.4" volume_type="Standard"/>
                    <nozzle id="0" extruder_id="1" nozzle_diameter="0.4" volume_type="Standard"/></plate>
                  <plate><metadata key="index" value="2"/><metadata key="printer_model_id" value="N6"/>
                    <metadata key="filament_maps" value="1 2 2"/>
                    <filament id="1" type="PETG" color="#00000000" group_id="0" nozzle_diameter="0.4" volume_type="Standard"/>
                    <filament id="3" type="PLA-S" color="#00000000" group_id="1" nozzle_diameter="0.4" volume_type="Standard"/>
                    <nozzle id="0" extruder_id="1" nozzle_diameter="0.4" volume_type="Standard"/>
                    <nozzle id="1" extruder_id="2" nozzle_diameter="0.4" volume_type="Standard"/></plate>
                </config>
                """);
        foreach (string name in new[] { "Metadata/plate_1.gcode", "Metadata/plate_2.gcode" })
        {
            using var gcode = new StreamWriter(zip.CreateEntry(name).Open());
            string used = name.EndsWith("1.gcode", StringComparison.Ordinal) ? "2" : "1,3";
            gcode.Write($"""
                ; HEADER_BLOCK_START
                ; filament: {used}
                ; HEADER_BLOCK_END
                ; CONFIG_BLOCK_START
                ; printer_model = X2D
                ; filament_type = PETG;PETG;PLA-S
                ; filament_colour = #00000000;#875718;#00000000
                ; physical_extruder_map = 1,0
                ; nozzle_diameter = 0.4,0.4
                ; nozzle_volume_type = Standard,Standard
                ; filament_map = 1,1,2
                ; filament_nozzle_map = 0,0,1
                ; CONFIG_BLOCK_END
                G1 X1 E1
                """);
        }
        return file;
    }
}
