using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class NozzlePreflightTests
{
    private const string Idle = """
        {"print":{"msg":0,"command":"push_status","gcode_state":"IDLE","nozzle_diameter":"0.4","nozzle_type":"HS01",
        "device":{"nozzle":{"exist":3,"info":[{"id":1,"diameter":"0.6","type":"HH05"},{"id":0,"diameter":0.6,"type":"HH01"}]},
        "extruder":{"info":[{"id":1,"info":8,"hnow":1},{"id":0,"info":8,"hnow":0}]}},
        "ams":{"ams_exist_bits":"1","tray_exist_bits":"1","ams":[{"id":"0","tray":[{"id":"0","tray_type":"PLA","tray_color":"112233FF"}]}]}}}
        """;

    private const string Code = """
        ; HEADER_BLOCK_START
        ; filament: 1
        ; HEADER_BLOCK_END
        ; CONFIG_BLOCK_START
        ; printer_model = Bambu Lab X2D
        ; filament_type = PLA
        ; filament_colour = #112233
        ; nozzle_diameter = 0.6,0.6
        ; nozzle_volume_type = High Flow,High Flow
        ; physical_extruder_map = 1,0
        ; filament_map = 1
        ; filament_nozzle_map = 0
        ; CONFIG_BLOCK_END
        G1 X1 Y1 E1
        """;

    private const string Plate = """
        <config><plate><metadata key="index" value="1"/><metadata key="printer_model_id" value="N6"/>
        <metadata key="nozzle_diameters" value="0.6,0.6"/><metadata key="nozzle_volume_type" value="1 1"/>
        <filament id="1" type="PLA" color="#112233" group_id="0" nozzle_diameter="0.60" volume_type="High Flow"/>
        <nozzle id="0" extruder_id="1" nozzle_diameter="0.6" volume_type="High Flow"/></plate></config>
        """;

    private static PrintRequest Request(string source = "fixture") =>
        new(new("usb", source, "test.gcode.3mf"), 1, [new("1", "ams-0/slot-0")], true, []);

    private static MemoryStream Package(string plate, string code)
    {
        var file = new MemoryStream();
        using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        using (var xml = new StreamWriter(zip.CreateEntry("Metadata/slice_info.config").Open())) xml.Write(plate);
        using (var gcode = new StreamWriter(zip.CreateEntry("Metadata/plate_1.gcode").Open())) gcode.Write(code);
        return file;
    }

    private static BambuSlice Slice(string plate = Plate, string code = Code)
    {
        using var file = Package(plate, code);
        return BambuSlice.ReadPackage(file, 1);
    }

    private static BambuReports Ready(string baseline = Idle)
    {
        var reports = new BambuReports("20P000000000001");
        Merge(reports, baseline);
        return reports;
    }

    [Fact]
    public void DedicatedSupportStillRequiresMatchingNozzleAndOccupiedSupportSlot()
    {
        var plate = Plate.Replace("type=\"PLA\"", "type=\"PLA-S\" tray_info_idx=\"GFS05\"", StringComparison.Ordinal);
        var code = Code.Replace("filament_type = PLA", "filament_type = PLA\n; filament_is_support = 1\n; filament_ids = GFS05", StringComparison.Ordinal);
        var slice = Slice(plate, code);
        var support = Idle.Replace("PLA", "PLA-S", StringComparison.Ordinal);
        var reports = Ready(support);
        var request = Request();
        Assert.Equal([0], reports.Prepare(slice, request with { AllowColorMismatch = false }));
        Assert.Throws<InvalidOperationException>(() => Ready().Prepare(slice, request));
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request with { Filaments = [new("1", "ams-0/slot-1")] }));
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request with { Filaments = [new("2", "ams-0/slot-0")] }));
        var opaqueMismatch = Ready(support.Replace("112233FF", "11223300", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => opaqueMismatch.Prepare(slice, request with { AllowColorMismatch = false }));
        Assert.Equal([0], opaqueMismatch.Prepare(slice, request));
        var wrongNozzle = Ready(support.Replace("HH05", "HS01", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => wrongNozzle.Prepare(slice, request));
        var wrongTool = Slice(plate, code.Replace("filament_map = 1", "filament_map = 2", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(wrongTool, request));
        Merge(reports, """{"print":{"msg":1,"ams":{"tray_exist_bits":"0"}}}""");
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request));
    }

    private static void Merge(BambuReports reports, string message) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(message)), DateTimeOffset.UtcNow, strict: true));

    private static void RejectAtBothChecks(BambuReports reports, BambuSlice slice)
    {
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, Request()));
        Assert.Throws<InvalidOperationException>(() =>
            BambuJobs.StartCommand(reports, Request(), slice, "/media/usb0/test.gcode.3mf", "test", true));
    }

    private static void AcceptAtBothChecks(BambuReports reports, BambuSlice slice)
    {
        Assert.Equal([0], reports.Prepare(slice, Request()));
        var command = BambuJobs.StartCommand(reports, Request(), slice, "/media/usb0/test.gcode.3mf", "test", true);
        Assert.Equal("project_file", (string?)command["command"]);
    }

    private static JsonElement Specs(BambuReports reports, string id)
    {
        var entity = reports.Observe(["toolheads"]).Entities.Single(e => e.Id == id);
        Assert.Contains(entity.Components, c => c.Type == "faber.nozzle");
        var component = Assert.Single(entity.Components, c => c.Type == "bambu.nozzle");
        using var doc = JsonDocument.Parse(component.PayloadJson);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void InspectionKeepsPerNozzleEvidenceAndInvalidatesMissingOrConflictingFields()
    {
        var reports = Ready();
        var head = Specs(reports, "nozzle-1");
        Assert.Equal(0.6m, head.GetProperty("diameterMm").GetDecimal());
        Assert.Equal("HH05", head.GetProperty("typeCode").GetString());
        Assert.Equal("High Flow", head.GetProperty("flowType").GetString());
        Assert.Equal(1, head.GetProperty("extruderId").GetInt32());
        Assert.Equal("HH01", Specs(reports, "nozzle-0").GetProperty("typeCode").GetString());
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":1,"type":"HS01-0.4"}]}}}}""");
        head = Specs(reports, "nozzle-1");
        Assert.True(head.GetProperty("conflict").GetBoolean());
        Assert.Equal(JsonValueKind.Null, head.GetProperty("diameterMm").ValueKind);
        Merge(reports, """{"print":{"msg":0,"command":"push_status","gcode_state":"IDLE","nozzle_diameter":0.6,"device":{"nozzle":{"exist":2,"info":[{"id":1}]}}}}""");
        head = Specs(reports, "nozzle-1");
        Assert.Equal(JsonValueKind.Null, head.GetProperty("diameterMm").ValueKind);
        Assert.Equal(JsonValueKind.Null, head.GetProperty("flowType").ValueKind);
    }

    [Theory]
    [InlineData("0.4")]
    [InlineData("0.6")]
    public async Task PreUploadRejectsStandardAgainstHighFlowEvenWithColorOverride(string diameter)
    {
        using var file = Package(
            Plate.Replace("0.6", diameter, StringComparison.Ordinal).Replace("High Flow", "Standard", StringComparison.Ordinal)
                .Replace("1 1", "0 0", StringComparison.Ordinal),
            Code.Replace("0.6", diameter, StringComparison.Ordinal).Replace("High Flow", "Standard", StringComparison.Ordinal));
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, file.ToArray());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct = deadline.Token;
            const string serial = "20P000000000001";
            await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
            var driver = new BambuJobs(null!, token => BambuJobSession.OpenAsync(("127.0.0.1", serial, "testcode"), broker.Port, [broker.Root], token));
            var result = driver.ValidateAsync(Request(path), ct);
            await broker.Request.Task.WaitAsync(ct);
            await broker.ReportAsync(Idle, ct);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => result);
            Assert.Contains(diameter, error.Message);
            Assert.Contains("Standard", error.Message);
            Assert.Contains("High Flow", error.Message);
            Assert.Equal(1, broker.RequestCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UsesOnlySelectedPhysicalExtruderAndFollowsItsCurrentNozzle()
    {
        var reports = Ready();
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":0,"type":"HS01","diameter":0.4}]}}}}""");
        Assert.Equal([0], reports.Prepare(Slice(), Request()));
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":0},{"id":0,"hnow":1}]}}}}""");
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(Slice(), Request()));
    }

    [Theory]
    [InlineData("""{"nozzle":{"info":[{"id":1,"diameter":0.4}]}}""")]
    [InlineData("""{"nozzle":{"info":[{"id":1,"diameter":null}]}}""")]
    [InlineData("""{"nozzle":{"info":[{"id":1,"type":"HS01"}]}}""")]
    [InlineData("""{"nozzle":{"info":[{"id":1,"type":"N/A"}]}}""")]
    [InlineData("""{"nozzle":{"info":[{"id":1,"type":"HH05-0.4"}]}}""")]
    [InlineData("""{"nozzle":{"info":[{"id":1},{"id":1}]}}""")]
    [InlineData("""{"extruder":{"info":[{"id":0,"hnow":1}]}}""")]
    [InlineData("""{"extruder":{"info":[{"id":1,"info":0}]}}""")]
    public void StartRechecksChangesAfterUpload(string device)
    {
        var reports = Ready();
        var slice = Slice();
        Assert.Equal([0], reports.Prepare(slice, Request()));
        Merge(reports, "{\"print\":{\"msg\":1,\"device\":" + device + "}}");
        Assert.Throws<InvalidOperationException>(() => BambuJobs.StartCommand(reports, Request(), slice, "/media/usb0/test.gcode.3mf", "test", true));
    }

    [Theory]
    [InlineData("physical_extruder_map = 1,0", "physical_extruder_map = 1,1")]
    [InlineData("physical_extruder_map = 1,0", "")]
    [InlineData("filament_nozzle_map = 0", "filament_nozzle_map = 1")]
    [InlineData("nozzle_volume_type = High Flow,High Flow", "nozzle_volume_type = Standard,High Flow")]
    public void UnknownOrInconsistentSliceMappingCannotStart(string from, string to)
    {
        var reports = Ready();
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(Slice(Plate, Code.Replace(from, to, StringComparison.Ordinal)), Request()));
    }

    [Fact]
    public async Task FreshSessionRejectsChangedFlowBeforePublishingStart()
    {
        var slice = Slice();
        Assert.Equal([0], Ready().Prepare(slice, Request()));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        const string serial = "20P000000000001";
        await using var broker = await BrokerPrinter.StartAsync(serial, "testcode");
        var opening = BambuJobSession.OpenAsync(("127.0.0.1", serial, "testcode"), broker.Port, [broker.Root], ct);
        await broker.Request.Task.WaitAsync(ct);
        await broker.ReportAsync(Idle.Replace("HH05", "HS01", StringComparison.Ordinal), ct);
        using var session = await opening;
        var receipt = await session.SendAsync(
            reports => BambuJobs.StartCommand(reports, Request(), slice, "/media/usb0/test.gcode.3mf", "test", true), "test", ct);
        Assert.Equal("notSent", receipt.Outcome);
        Assert.Contains("Standard", receipt.Message);
        Assert.Equal(1, broker.RequestCount);
    }

    [Fact]
    public void BareGcodeUsesTheSameGuardAndDoesNotTrustGlobalValues()
    {
        using var code = new MemoryStream(Encoding.UTF8.GetBytes(Code));
        var slice = BambuSlice.ReadGcode(code);
        var reports = Ready();
        var request = Request() with { File = new("usb", "fixture", "bare.gcode") };
        Assert.Equal([0], reports.Prepare(slice, request));
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":1,"type":"HS01"}]}}}}""");
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(slice, request));
    }

    [Theory]
    [InlineData("extruder_id=\"1\"", "extruder_id=\"2\"")]
    [InlineData("group_id=\"0\"", "group_id=\"1\"")]
    [InlineData("value=\"1 1\"", "value=\"0 1\"")]
    [InlineData("value=\"0.6,0.6\"", "value=\"0.4,0.6\"")]
    [InlineData("nozzle_diameter=\"0.60\"", "")]
    public void ConflictingPlateEvidenceCannotBeOverriddenByGcode(string from, string to)
    {
        var reports = Ready();
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(Slice(Plate.Replace(from, to, StringComparison.Ordinal)), Request()));
    }

    [Fact]
    public void ReportedRemovalInvalidatesBothSpecAndPresenceEvidence()
    {
        var reports = Ready();
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":1}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":3},"extruder":{"info":[{"id":1,"hnow":1,"info":8}]}}}}""");
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(Slice(), Request()));
        Assert.Equal(JsonValueKind.Null, Specs(reports, "nozzle-1").GetProperty("typeCode").ValueKind);
    }

    [Theory]
    [InlineData("""{"id":1,"info":0}""")]
    [InlineData("""{"id":1,"info":0,"hnow":255}""")]
    public void HotendDetectionAfterRemovalCannotReviveStaleSpecs(string absent)
    {
        var reports = Ready();
        Merge(reports, "{\"print\":{\"msg\":1,\"device\":{\"extruder\":{\"info\":[" + absent + "]}}}}");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"info":8,"hnow":1}]}}}}""");
        Assert.Throws<InvalidOperationException>(() => reports.Prepare(Slice(), Request()));
    }

    [Theory]
    [InlineData("""{"id":1,"hnow":255}""", true)]
    [InlineData("""{"id":1,"hnow":null}""", true)]
    [InlineData("""{"id":1,"hnow":255}""", false)]
    [InlineData("""{"id":1,"hnow":0}""", false)]
    public void RebindingRequiresFreshSpecsEvenWhenRemovalArrivesLater(string transition, bool removed)
    {
        var reports = Ready();
        var slice = Slice();
        Assert.Equal([0], reports.Prepare(slice, Request()));
        Merge(reports, "{\"print\":{\"msg\":1,\"device\":{\"extruder\":{\"info\":[" + transition + "]}}}}");
        if (removed)
            Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"info":0}]}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":1,"info":8}]}}}}""");
        RejectAtBothChecks(reports, slice);
        Assert.Equal(JsonValueKind.Null, Specs(reports, "nozzle-1").GetProperty("diameterMm").ValueKind);
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":1,"diameter":0.6}]}}}}""");
        RejectAtBothChecks(reports, slice);
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":1,"type":"HH05"}]}}}}""");
        Assert.Equal([0], reports.Prepare(slice, Request()));
    }

    [Fact]
    public void AChangeOfBindingsCanIncludeFreshSpecsInTheSameFrame()
    {
        var reports = Ready();
        Merge(reports, """
            {"print":{"msg":1,"device":{"nozzle":{"info":[{"id":0,"type":"HH01","diameter":0.6},{"id":1,"type":"HS01","diameter":0.4}]},
            "extruder":{"info":[{"id":1,"hnow":0,"info":8},{"id":0,"hnow":1,"info":8}]}}}}
            """);
        Assert.Equal([0], reports.Prepare(Slice(), Request()));
        Assert.Equal("HS01", Specs(reports, "nozzle-1").GetProperty("typeCode").GetString());
    }

    [Theory]
    [InlineData("""<metadata key="filament_maps" value="2"/>""")]
    [InlineData("""<metadata key="filament_maps" value=""/>""")]
    [InlineData("""<metadata key="filament_maps"/>""")]
    [InlineData("""<metadata key="filament_maps" value="1"/><metadata key="filament_maps" value="2"/>""")]
    [InlineData("""<nozzle id="1" extruder_id="2" nozzle_diameter="0.6" volume_type="High Flow"/>""")]
    [InlineData("""<nozzle id="0" extruder_id="1" nozzle_diameter="0.6" volume_type="High Flow"/>""")]
    public void PlateMustAgreeOnFilamentMappingAndAllUsedNozzleGroups(string extra)
    {
        var reports = Ready();
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":0,"type":"HS01"}]}}}}""");
        RejectAtBothChecks(reports, Slice(Plate.Replace("</plate>", extra + "</plate>", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReplacingAnInvalidExtruderListCannotReviveOldSpecs()
    {
        var reports = Ready();
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":null}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":1,"info":8}]}}}}""");
        RejectAtBothChecks(reports, Slice());
    }

    [Fact]
    public void MountingAnotherNozzleCannotReuseItsEarlierUnboundSpecs()
    {
        var reports = Ready();
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":7,"info":[{"id":2,"diameter":0.6,"type":"HH01"}]}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":2,"info":8}]}}}}""");
        RejectAtBothChecks(reports, Slice());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FirstBindingAfterMissingExtruderRowRequiresNewSpecs(bool invalidList, bool fresh)
    {
        var reports = Ready(invalidList
            ? Idle.Replace("\"hnow\":0", "\"hnow\":null", StringComparison.Ordinal)
            : Idle.Replace("""{"id":1,"info":8,"hnow":1},""", string.Empty, StringComparison.Ordinal));
        if (invalidList)
            Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":null}}}}""");
        int nozzle = invalidList ? 0 : 1;
        string spec = fresh ? $$$"""{"id":{{{nozzle}}},"diameter":0.6,"type":"HH01"}""" : string.Empty;
        string row = $$$"""{"id":1,"hnow":{{{nozzle}}},"info":8}""";
        MergeBindings(reports, row, spec);
        if (fresh)
            AcceptAtBothChecks(reports, Slice());
        else
            RejectAtBothChecks(reports, Slice());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SameFrameHandoffUsesOnlyNewSpecsRegardlessOfRowOrder(bool reverse, bool fresh)
    {
        var reports = Ready();
        const string previous = """{"id":0,"hnow":255,"info":0}""";
        const string current = """{"id":1,"hnow":0,"info":8}""";
        string rows = reverse ? current + "," + previous : previous + "," + current;
        string spec = fresh ? """{"id":0,"diameter":0.6,"type":"HH05"}""" : string.Empty;
        MergeBindings(reports, rows, spec, single: true);
        if (fresh)
        {
            AcceptAtBothChecks(reports, Slice());
            Assert.Equal("HH05", Specs(reports, "nozzle-0").GetProperty("typeCode").GetString());
        }
        else
        {
            RejectAtBothChecks(reports, Slice());
        }
    }

    private static void MergeBindings(BambuReports reports, string rows, string spec, bool single = false)
    {
        string inventory = single ? "\"exist\":1," : string.Empty;
        string nozzle = single || spec.Length != 0 ? "\"nozzle\":{" + inventory + "\"info\":[" + spec + "]}," : string.Empty;
        Merge(reports, "{\"print\":{\"msg\":1,\"device\":{" + nozzle + "\"extruder\":{\"info\":[" + rows + "]}}}}");
    }

    [Fact]
    public void E3DFlowMatchesStudioEnumFiveOnlyOnAnE3DNozzle()
    {
        static string E3D(string text) => text.Replace("0.6", "0.4", StringComparison.Ordinal)
            .Replace("High Flow", "E3D High Flow", StringComparison.Ordinal);
        var reports = Ready();
        var plate = E3D(Plate).Replace("1 1", "5 5", StringComparison.Ordinal);
        var slice = Slice(plate, E3D(Code));
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":1,"type":"HB01","diameter":0.4}]}}}}""");
        AcceptAtBothChecks(reports, slice);
        RejectAtBothChecks(reports, Slice(plate.Replace("5 5", "1 5", StringComparison.Ordinal), E3D(Code)));
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":1,"type":"HH01"}]}}}}""");
        RejectAtBothChecks(reports, slice);
    }

    [Fact]
    public void BareGcodeCannotAssignOneNozzleGroupToTwoExtruders()
    {
        string text = Code.Replace("filament: 1", "filament: 1,2", StringComparison.Ordinal)
            .Replace("filament_type = PLA", "filament_type = PLA;PLA", StringComparison.Ordinal)
            .Replace("filament_colour = #112233", "filament_colour = #112233;#112233", StringComparison.Ordinal)
            .Replace("filament_map = 1", "filament_map = 1,2", StringComparison.Ordinal)
            .Replace("filament_nozzle_map = 0", "filament_nozzle_map = 0,0", StringComparison.Ordinal);
        using var code = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var slice = BambuSlice.ReadGcode(code);
        var request = Request() with { File = new("usb", "fixture", "bare.gcode"), Filaments = [new("1", "ams-0/slot-0"), new("2", "ams-0/slot-0")] };
        Assert.Throws<InvalidOperationException>(() => Ready().Prepare(slice, request));
    }
}
