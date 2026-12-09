using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuComponentsTests
{
    // Reduced H2D push_all, first two of four AMS units. Device identifiers, unrelated
    // fields and two units are omitted; existence masks are narrowed to those units.
    // https://github.com/greghesp/ha-bambulab/issues/1238
    // https://github.com/user-attachments/files/19945247/config_entry-bambu_lab-01JS3XQ0SN4KQPHKG2NK8QCT3B.2.json
    internal const string DualAms = """
        {"print":{"command":"push_status","gcode_state":"RUNNING","nozzle_temper":159,
          "device":{"extruder":{"state":2,"info":[{"id":0,"hnow":0,"temp":14418140},{"id":1,"hnow":1,"temp":5767327}]},
                    "nozzle":{"exist":3,"info":[{"id":0},{"id":1}]}},
          "ams":{"ams_exist_bits":"3","tray_exist_bits":"7d","ams":[
            {"id":"0","info":"1003","tray":[{"id":"0","tray_type":"PETG"},{"id":"1"},{"id":"2","tray_type":"PETG"},{"id":"3","tray_type":"PETG"}]},
            {"id":"1","info":"1103","tray":[{"id":"0","tray_type":"PETG"},{"id":"1","tray_type":"PETG"},{"id":"2","tray_type":"PETG"},{"id":"3"}]}]}}}
        """;

    [Fact]
    public void Maps_reported_nozzles_slots_temperatures_and_direct_connections()
    {
        var reports = new BambuReports();
        Merge(reports, DualAms);
        var snap = reports.Observe(["feeders", "toolheads", "status", "vendor.missing"]);
        Assert.Equal(14, snap.Entities.Length);
        Assert.Equal(15, snap.Relations.Length);
        Assert.Equal("complete", Coverage(snap, "toolheads"));
        Assert.Equal("complete", Coverage(snap, "feeders"));
        Assert.Equal("unsupported", Coverage(snap, "vendor.missing"));
        Assert.Contains(new PrinterRelation("ams-0", "feeds", "nozzle-0"), snap.Relations);
        Assert.Contains(new PrinterRelation("ams-1", "feeds", "nozzle-1"), snap.Relations);
        Assert.Equal(220, Field(snap, "nozzle-0", "faber.temperature", "celsius").GetDouble());
        Assert.Equal(159, Field(snap, "nozzle-1", "faber.temperature", "celsius").GetDouble());
        Assert.Equal("PETG", Field(snap, "ams-1/slot-0", "faber.filament-slot", "material").GetString());
        Assert.False(Field(snap, "ams-0/slot-1", "faber.filament-slot", "occupied").GetBoolean());
        Assert.Equal(159, Field(snap, "printer", "faber.print-status", "nozzleCelsius").GetDouble());
    }

    [Fact]
    public void Merges_deltas_by_device_ids_and_does_not_guess_unknown_wiring()
    {
        var reports = new BambuReports();
        Merge(reports, DualAms);
        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"temp":5898400}]}},
              "ams":{"ams":[{"id":"1","info":"1e03","tray":[{"id":"2","tray_type":"ABS"}]}]}}}
            """);
        var snap = reports.Observe(["toolheads", "feeders"]);
        Assert.Equal(14, snap.Entities.Length);
        Assert.Equal(160, Field(snap, "nozzle-1", "faber.temperature", "celsius").GetDouble());
        Assert.Equal(220, Field(snap, "nozzle-0", "faber.temperature", "celsius").GetDouble());
        Assert.DoesNotContain(snap.Relations, r => r.From == "ams-1" && r.Kind == "feeds");
        var feeders = reports.Observe(["feeders"]);
        Assert.Single(feeders.Sections);
        Assert.DoesNotContain(feeders.Relations, r => r.Kind == "feeds");
        Assert.Equal("ABS", Field(feeders, "ams-1/slot-2", "faber.filament-slot", "material").GetString());
    }

    [Fact]
    public void Distinguishes_missing_inventory_from_empty_or_partial_inventory()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"gcode_state":"IDLE","ams":{"ams":[{"id":"0","tray":[{"id":"0"}]}]}}}""");
        var delta = reports.Observe(["toolheads", "feeders"]);
        Assert.Equal("partial", Coverage(delta, "feeders"));
        Assert.Equal(JsonValueKind.Null, Field(delta, "ams-0/slot-0", "faber.filament-slot", "occupied").ValueKind);
        Assert.DoesNotContain(delta.Entities, e => e.Id.StartsWith("nozzle-"));

        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE","nozzle_temper":32}}""");
        var noData = reports.Observe(["toolheads", "feeders"]);
        Assert.Single(noData.Entities);
        Assert.Equal("unsupported", Coverage(noData, "toolheads"));
        Assert.NotEqual("complete", Coverage(noData, "feeders"));
        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE","ams":{"ams":[],"ams_exist_bits":"0"}}}""");
        Assert.Equal("complete", Coverage(reports.Observe(["feeders"]), "feeders"));
    }

    [Fact]
    public async Task Brand_listing_uses_the_same_protocol_reader_and_checks_target_before_credentials()
    {
        var reports = new BambuReports();
        Merge(reports, DualAms);
        var current = new TestCurrent();
        var client = new BambuLanDriver(current, (_, _, _, sections, _) => Task.FromResult(reports.Observe(sections)));
        var units = await client.ListAmsAsync(default);
        Assert.Equal("complete", units.Coverage);
        Assert.Equal(2, units.Units.Length);
        Assert.Equal(8, units.Units.Sum(u => u.Slots.Length));
        Assert.Equal("PETG", units.Units[1].Slots[0].Material);
        Assert.Equal(new[] { "target:bambu/lan", "credential:bambu/lan" }, current.Calls);

        current.Calls.Clear();
        current.Target = new("unit", new("host", null));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListAmsAsync(default));
        Assert.Contains("序列号", error.Message);
        Assert.Equal(new[] { "target:bambu/lan" }, current.Calls);
    }

    [Fact]
    public void Bitmap_evidence_for_unlisted_slots_keeps_inventory_partial()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"ams":{"ams_exist_bits":"1","tray_exist_bits":"8","ams":[{"id":"0","info":"1003","tray":[{"id":"0"}]}]}}}""");
        var snapshot = reports.Observe(["feeders"]);
        Assert.Equal("partial", Coverage(snapshot, "feeders"));
        Assert.DoesNotContain(snapshot.Entities, e => e.Id == "ams-0/slot-3");
    }
    private sealed class TestCurrent : ICurrentPrinter
    {
        public PrinterTarget Target { get; set; } = new("test", new("localhost", "01P00A000000001"));
        public List<string> Calls { get; } = [];
        public PrinterTarget GetTarget(string key) { Calls.Add("target:" + key); return Target; }
        public string? ReadCredential(string key) { Calls.Add("credential:" + key); return "testcode"; }
    }

    private static void Merge(BambuReports reports, string json) =>
        reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), DateTimeOffset.UtcNow);
    private static string Coverage(PrinterObservation snap, string name) => snap.Sections.Single(s => s.Section == name).Coverage;
    private static JsonElement Field(PrinterObservation snap, string id, string type, string name)
    {
        var component = snap.Entities.Single(e => e.Id == id).Components.Single(c => c.Type == type);
        using var json = JsonDocument.Parse(component.PayloadJson);
        return json.RootElement.GetProperty(name).Clone();
    }
}
