using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuTemperatureTests
{
    private const string Section = "temperatures";
    private const string Component = "bambu.temperature";
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Discovers_and_reports_both_readings_from_the_bound_extruders()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);

        Assert.Contains(Section, reports.Observe([]).AvailableSections, StringComparer.Ordinal);
        var observation = reports.Observe([Section]);
        Assert.Equal("partial", Coverage(observation));
        AssertTemperature(observation, "nozzle-0", 220, 220);
        AssertTemperature(observation, "nozzle-1", 159, 88);
        Assert.DoesNotContain(observation.Entities, entity => entity.Id.StartsWith("ams-", StringComparison.Ordinal));
    }

    [Fact]
    public void A_changed_binding_requires_a_new_temperature_even_when_rows_change_order()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);
        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":1},{"id":0}]}}}}
            """);
        var reordered = reports.Observe([Section]);
        AssertTemperature(reordered, "nozzle-0", 220, 220);
        AssertTemperature(reordered, "nozzle-1", 159, 88);

        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":0,"temp":5898400},{"id":0,"hnow":1}]}}}}
            """);
        var rebound = reports.Observe([Section]);
        AssertTemperature(rebound, "nozzle-0", 160, 90);
        AssertTemperature(rebound, "nozzle-1", null, null);

        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":1,"temp":5898400}]}}}}
            """);
        var ambiguous = reports.Observe([Section]);
        AssertTemperature(ambiguous, "nozzle-0", null, null);
        AssertTemperature(ambiguous, "nozzle-1", null, null);
    }

    [Theory]
    [InlineData("""{"info":null}""")]
    [InlineData("""{"info":{}}""")]
    [InlineData("null")]
    public void Malformed_extruders_require_new_bindings_and_readings(string extruder)
    {
        var reports = CompleteTemperatures();
        Merge(reports, $$$"""{"print":{"msg":1,"device":{"extruder":{{{extruder}}} } }}""");
        var invalid = reports.Observe([Section, "feeders"]);
        AssertTemperature(invalid, "nozzle-0", null, null);
        AssertTemperature(invalid, "nozzle-1", null, null);
        Assert.DoesNotContain(invalid.Relations, relation => relation.Kind == "feeds");
        AssertTemperature(invalid, "bed", 43, 0);
        AssertTemperature(invalid, "chamber", 30, 40);
        Assert.Equal("partial", Coverage(invalid));

        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"temp":14418140},{"id":1,"hnow":0}]}}}}
            """);
        AssertTemperature(reports.Observe([Section]), "nozzle-0", null, null);
        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"hnow":1,"temp":14418140},{"id":1,"temp":5898400}]}}}}
            """);
        var recovered = reports.Observe([Section, "feeders"]);
        AssertTemperature(recovered, "nozzle-0", 160, 90);
        AssertTemperature(recovered, "nozzle-1", 220, 220);
        Assert.Contains(new PrinterRelation("ams-1", "feeds", "nozzle-0"), recovered.Relations);
        Assert.Equal("complete", Coverage(recovered));
    }

    [Theory]
    [InlineData("""{"info":null}""")]
    [InlineData("""{"info":{}}""")]
    [InlineData("null")]
    public void Malformed_nozzle_inventory_cannot_revive_old_bindings(string nozzle)
    {
        var reports = CompleteTemperatures();
        Merge(reports, $$$"""
            {"print":{"msg":1,"device":{"nozzle":{{{nozzle}}},"extruder":{"info":[{"id":1,"hnow":0,"temp":5898400}]}} }}
            """);
        var invalid = reports.Observe([Section, "toolheads", "feeders"]);
        Assert.DoesNotContain(invalid.Entities, entity => entity.Id.StartsWith("nozzle-", StringComparison.Ordinal));
        Assert.DoesNotContain(invalid.Relations, relation => relation.Kind == "feeds");
        AssertTemperature(invalid, "bed", 43, 0);
        AssertTemperature(invalid, "chamber", 30, 40);
        Assert.Equal("partial", Coverage(invalid));
        Assert.Equal("partial", invalid.Sections.Single(section => section.Section == "toolheads").Coverage);

        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":3,"info":[{"id":0},{"id":1}]}}}}""");
        var recovered = reports.Observe([Section, "feeders"]);
        AssertTemperature(recovered, "nozzle-0", 160, 90);
        AssertTemperature(recovered, "nozzle-1", null, null);
        Assert.Equal(new PrinterRelation("ams-1", "feeds", "nozzle-0"),
            Assert.Single(recovered.Relations, relation => relation.Kind == "feeds"));
    }

    [Theory]
    [InlineData("""{"info":null}""")]
    [InlineData("""{"info":[]}""")]
    [InlineData("null")]
    public void Malformed_chamber_info_invalidates_only_chamber_readings(string ctc)
    {
        var reports = CompleteTemperatures();
        Merge(reports, $$$"""{"print":{"msg":1,"device":{"ctc":{{{ctc}}},"bed_temp":44} }}""");
        var invalid = reports.Observe([Section]);
        AssertTemperature(invalid, "chamber", null, null);
        AssertTemperature(invalid, "bed", 44, 0);
        AssertTemperature(invalid, "nozzle-0", 220, 220);
        Assert.Equal("partial", Coverage(invalid));

        Merge(reports, """{"print":{"msg":1,"device":{"ctc":{"info":{"temp":31}}}}}""");
        var recovered = reports.Observe([Section]);
        AssertTemperature(recovered, "chamber", 31, 0);
        Assert.Equal("complete", Coverage(recovered));
    }

    [Fact]
    public void An_explicitly_removed_nozzle_needs_a_fresh_binding_and_temperature_after_reinstallation()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":2}}}}""");
        Assert.DoesNotContain(reports.Observe([Section]).Entities, entity => entity.Id == "nozzle-0");

        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":3}}}}""");
        var reinstalled = reports.Observe([Section, "feeders"]);
        AssertTemperature(reinstalled, "nozzle-0", null, null);
        AssertTemperature(reinstalled, "nozzle-1", 159, 88);
        Assert.DoesNotContain(new PrinterRelation("ams-0", "feeds", "nozzle-0"), reinstalled.Relations);

        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"temp":5898400}]}}}}""");
        AssertTemperature(reports.Observe([Section]), "nozzle-0", null, null);
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"hnow":0,"temp":5898400}]}}}}""");
        AssertTemperature(reports.Observe([Section]), "nozzle-0", 160, 90);
    }

    [Fact]
    public void The_same_frames_presence_mask_overrides_a_conflicting_binding()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);
        Merge(reports, """
            {"print":{"msg":1,"device":{"nozzle":{"exist":2},"extruder":{"info":[{"id":0,"hnow":0,"temp":5898400}]}}}}
            """);
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":3}}}}""");

        AssertTemperature(reports.Observe([Section]), "nozzle-0", null, null);
    }

    [Fact]
    public void Retains_a_new_binding_when_presence_confirmation_arrives_in_a_later_frame()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);
        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":2}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"hnow":0,"temp":5898400}]}}}}""");
        Assert.DoesNotContain(reports.Observe([Section]).Entities, entity => entity.Id == "nozzle-0");

        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"info":[{"id":0}]}}}}""");
        Assert.DoesNotContain(reports.Observe([Section]).Entities, entity => entity.Id == "nozzle-0");

        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":3}}}}""");
        var confirmed = reports.Observe([Section, "feeders"]);
        AssertTemperature(confirmed, "nozzle-0", 160, 90);
        AssertTemperature(confirmed, "nozzle-1", 159, 88);
        Assert.Contains(new PrinterRelation("ams-0", "feeds", "nozzle-0"), confirmed.Relations);
    }

    [Fact]
    public void Keeps_binding_evidence_while_initial_presence_is_unknown()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"device":{"bed_temp":43,"extruder":{"info":[{"id":0,"hnow":0,"temp":14418140}]}}}}
            """);
        Assert.DoesNotContain(reports.Observe([Section]).Entities, entity => entity.Id == "nozzle-0");

        Merge(reports, """{"print":{"msg":1,"device":{"nozzle":{"exist":1,"info":[{"id":0}]}}}}""");

        var changed = reports.Observe([Section]);
        AssertTemperature(changed, "nozzle-0", 220, 220);
        Assert.Equal("partial", Coverage(changed));
    }

    [Fact]
    public void Does_not_reuse_a_temperature_observed_before_its_binding_is_known()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"nozzle_temper":220,"device":{"nozzle":{"exist":1,"info":[{"id":0}]},"extruder":{"info":[{"id":0,"temp":14418140}]}}}}
            """);
        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"hnow":0}]}}}}
            """);
        AssertTemperature(reports.Observe([Section]), "nozzle-0", null, null);

        Merge(reports, """
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"temp":14418140}]}}}}
            """);
        AssertTemperature(reports.Observe([Section]), "nozzle-0", 220, 220);
    }

    [Theory]
    [InlineData("-65377", 159d, null)]
    [InlineData("4294901919", 159d, null)]
    [InlineData("5832703", null, 88d)]
    [InlineData("159", 159d, 0d)]
    [InlineData("4294967295", null, null)]
    [InlineData("4294967296", null, null)]
    [InlineData("null", null, null)]
    public void Packed_nozzle_temperatures_decode_each_half_independently(string packed, double? celsius, double? target)
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);
        Merge(reports, $$$"""
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"temp":{{{packed}}} }]}} }}
            """);

        AssertTemperature(reports.Observe([Section]), "nozzle-1", celsius, target);
    }

    [Fact]
    public void Legacy_fields_retain_unmentioned_readings_and_replace_explicit_invalid_values()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"bed_temper":36.5,"bed_target_temper":60,"chamber_temper":25.5,"ctt":40}}
            """);
        var full = reports.Observe([Section]);
        AssertTemperature(full, "bed", 36.5, 60);
        AssertTemperature(full, "chamber", 25.5, 40);

        Merge(reports, """
            {"print":{"msg":1,"bed_target_temper":0,"chamber_temper":null,"nozzle_temper":159}}
            """);
        var delta = reports.Observe([Section]);
        AssertTemperature(delta, "bed", 36.5, 0);
        AssertTemperature(delta, "chamber", null, 40);
        Assert.DoesNotContain(delta.Entities, entity => entity.Id.StartsWith("nozzle-", StringComparison.Ordinal));

        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE"}}""");
        var reset = reports.Observe([Section]);
        Assert.Single(reset.Entities);
        Assert.Equal("partial", Coverage(reset));
        Assert.DoesNotContain(Section, reports.Observe([]).AvailableSections, StringComparer.Ordinal);
    }

    [Fact]
    public void Packed_component_fields_win_in_the_same_frame_including_an_unknown_half()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"bed_temper":36.5,"bed_target_temper":60,"chamber_temper":25.5,"ctt":40,
              "device":{"bed_temp":-65493,"ctc":{"info":{"temp":3342335}}}}}
            """);

        var observation = reports.Observe([Section, "status"]);
        AssertTemperature(observation, "bed", 43, null);
        AssertTemperature(observation, "chamber", null, 50);
        using var status = JsonDocument.Parse(observation.Entities.Single(entity => entity.Id == "printer")
            .Components.Single(component => component.Type == "faber.print-status").PayloadJson);
        Assert.Equal(36.5, status.RootElement.GetProperty("bedCelsius").GetDouble());

        Merge(reports, """{"print":{"msg":1,"bed_target_temper":0,"device":{"ctc":{"info":{}}}}}""");
        var delta = reports.Observe([Section]);
        AssertTemperature(delta, "bed", 43, 0);
        AssertTemperature(delta, "chamber", null, 50);
    }

    [Fact]
    public void Combined_requests_reuse_nozzle_entities_and_preserve_legacy_components()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);

        var observation = reports.Observe([Section, "toolheads", "feeders", Section]);

        Assert.Equal(14, observation.Entities.Length);
        Assert.Equal(15, observation.Relations.Length);
        Assert.Contains(new PrinterRelation("ams-0", "feeds", "nozzle-0"), observation.Relations);
        Assert.Contains(observation.Entities.Single(entity => entity.Id == "nozzle-0").Components,
            component => component.Type == "faber.temperature");
        AssertTemperature(observation, "nozzle-0", 220, 220);
    }

    [Fact]
    public void Temperatures_can_supply_the_nozzle_for_feeder_relations_without_adding_legacy_components()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);

        var observation = reports.Observe([Section, "feeders"]);

        Assert.DoesNotContain(observation.Entities.Single(entity => entity.Id == "nozzle-0").Components,
            component => component.Type == "faber.temperature");
        Assert.Contains(new PrinterRelation("ams-0", "feeds", "nozzle-0"), observation.Relations);
        AssertTemperature(observation, "nozzle-0", 220, 220);
    }

    [Theory]
    [InlineData("unknown-model", "complete")]
    [InlineData("N6", "partial")]
    [InlineData("N10", "partial")]
    [InlineData("O1D", "partial")]
    [InlineData("N7", "complete")]
    public void Coverage_requires_chamber_values_when_the_model_supports_chamber_temperature(string printerType, string coverage)
    {
        var reports = new BambuReports();
        Merge(reports, $$$"""
            {"print":{"msg":0,"printer_type":"{{{printerType}}}","device":{"bed_temp":43,
              "nozzle":{"exist":1,"info":[{"id":0}]},"extruder":{"info":[{"id":0,"hnow":0,"temp":14418140}]}} }}
            """);

        var missing = reports.Observe([Section]);
        Assert.Equal(coverage, Coverage(missing));
        Assert.DoesNotContain(missing.Entities, entity => entity.Id == "chamber");
        Merge(reports, """{"print":{"msg":1,"device":{"ctc":{"info":{"temp":2621470}}}}}""");
        Assert.Equal("complete", Coverage(reports.Observe([Section])));
    }

    [Fact]
    public void X2d_discovers_temperatures_even_before_readings_arrive()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"printer_type":"N6","gcode_state":"IDLE"}}""");

        Assert.Contains(Section, reports.Observe([]).AvailableSections, StringComparer.Ordinal);
        Assert.Equal("partial", Coverage(reports.Observe([Section])));
    }

    private static BambuReports CompleteTemperatures()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms);
        Merge(reports, """{"print":{"msg":1,"device":{"bed_temp":43,"ctc":{"info":{"temp":2621470}}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{},"nozzle":{},"ctc":{}}}}""");
        Assert.Equal("complete", Coverage(reports.Observe([Section])));
        return reports;
    }

    private static string Coverage(PrinterObservation observation) =>
        observation.Sections.Single(section => section.Section == Section).Coverage;

    private static void AssertTemperature(PrinterObservation observation, string id, double? celsius, double? target)
    {
        var component = Assert.Single(observation.Entities.Single(entity => entity.Id == id).Components,
            component => component.Type == Component);
        Assert.Equal(1, component.SchemaVersion);
        using var payload = JsonDocument.Parse(component.PayloadJson);
        Assert.Equal(celsius, ReadNullableDouble(payload.RootElement.GetProperty("celsius")));
        Assert.Equal(target, ReadNullableDouble(payload.RootElement.GetProperty("targetCelsius")));
    }

    private static double? ReadNullableDouble(JsonElement field) =>
        field.ValueKind == JsonValueKind.Null ? null : field.GetDouble();

    private static void Merge(BambuReports reports, string json) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), ObservedAt));
}
