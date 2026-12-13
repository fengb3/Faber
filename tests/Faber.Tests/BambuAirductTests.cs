using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuAirductTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    private const string X2dAirduct = """
        {"parts":[{"id":161,"state":90},{"id":16,"state":12},{"id":32,"state":286},
                  {"id":160,"state":50},{"id":48,"state":0}],
         "modeCur":0,"subMode":0,"modeList":[{"modeId":0,"ctrl":[16,32,160,48]},
                                           {"modeId":1,"ctrl":[16,160,48]}]}
        """;

    [Fact]
    public void Keeps_x2d_fan_sides_independent_and_omits_doors()
    {
        var reports = X2dReports();
        var discovered = reports.Observe([]);
        Assert.Contains("fans", discovered.AvailableSections, StringComparer.Ordinal);
        Assert.Contains("chamber", discovered.AvailableSections, StringComparer.Ordinal);
        Assert.Empty(Assert.Single(discovered.Entities).Components);

        var read = reports.Observe(["fans", "chamber", "vendor.other"]);
        Assert.Equal("complete", Coverage(read, "fans"));
        Assert.Equal("complete", Coverage(read, "chamber"));
        Assert.Equal("unsupported", Coverage(read, "vendor.other"));
        AssertFan(read, "fans/left", 2, "left", "auxiliary", 30, true);
        AssertFan(read, "fans/right", 10, "right", "auxiliary", 50, true);
        AssertFan(read, "fans/part", 1, null, "part", 12, true);
        AssertFan(read, "fans/exhaust", 3, null, "exhaust", 0, true);
        Assert.Equal(4, read.Entities.Count(entity => entity.Id.StartsWith("fans/", StringComparison.Ordinal)));

        MergeAirduct(reports, """{"parts":[{"id":32,"state":0}]}""");
        read = reports.Observe(["fans"]);
        AssertFan(read, "fans/left", 2, "left", "auxiliary", 0, true);
        AssertFan(read, "fans/right", 10, "right", "auxiliary", 50, true);
        Assert.DoesNotContain(read.Entities, entity => entity.Id == "chamber");
    }

    [Fact]
    public void Heating_changes_use_and_manual_control_without_changing_fan_identity()
    {
        var reports = X2dReports();
        MergeAirduct(reports, """{"modeCur":1}""");
        var read = reports.Observe(["chamber", "fans"]);
        AssertFan(read, "fans/left", 2, "left", "heating", 30, false);
        AssertFan(read, "fans/right", 10, "right", "filter", 50, true);

        var chamber = Payload(read, "chamber", "bambu.chamber");
        Assert.Equal(1, chamber.GetProperty("modeId").GetInt32());
        Assert.Equal("heating", chamber.GetProperty("mode").GetString());
        Assert.True(chamber.GetProperty("supportsActiveHeating").GetBoolean());
        var modes = chamber.GetProperty("modes");
        Assert.Contains("fans/left", ManualFans(modes[0]), StringComparer.Ordinal);
        Assert.DoesNotContain("fans/left", ManualFans(modes[1]), StringComparer.Ordinal);
        Assert.Contains("fans/right", ManualFans(modes[1]), StringComparer.Ordinal);

        var chamberOnly = reports.Observe(["chamber"]);
        Assert.DoesNotContain(chamberOnly.Entities, entity => entity.Id.StartsWith("fans/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1, "auxiliary")]
    [InlineData(0, "auxiliary")]
    [InlineData(1, "filter")]
    [InlineData(9, null)]
    public void Cooling_submode_affects_only_the_right_fan(int subMode, string? expected)
    {
        var reports = X2dReports();
        MergeAirduct(reports, $$$"""{"subMode":{{{subMode}}}}""");
        var read = reports.Observe(["fans", "chamber"]);
        AssertFan(read, "fans/left", 2, "left", "auxiliary", 30, true);
        AssertFan(read, "fans/right", 10, "right", expected, 50, true);
        Assert.Equal(subMode, Payload(read, "chamber", "bambu.chamber").GetProperty("subMode").GetInt32());
    }

    [Theory]
    [InlineData("N6", "left", "right")]
    [InlineData("N7", "right", "left")]
    public void The_same_part_ids_have_different_physical_positions_by_model(string model, string part2, string part10)
    {
        var reports = new BambuReports();
        Merge(reports, $$$"""{"print":{"msg":0,"printer_type":"{{{model}}}","device":{"airduct":{{{X2dAirduct}}} } }}""");
        var read = reports.Observe(["fans"]);
        AssertFan(read, "fans/" + part2, 2, part2, "auxiliary", 30, true);
        AssertFan(read, "fans/" + part10, 10, part10, "auxiliary", 50, true);
    }

    [Fact]
    public void Late_model_metadata_reprojects_parts_and_an_ambiguous_prefix_stays_generic()
    {
        var reports = new BambuReports();
        MergeAirduct(reports, X2dAirduct, 0);
        AssertFan(reports.Observe(["fans"]), "fans/2", 2, null, null, 30, true);
        Merge(reports, """{"print":{"msg":0,"printer_type":"N6"}}""");
        AssertFan(reports.Observe(["fans"]), "fans/left", 2, "left", "auxiliary", 30, true);

        var ambiguous = new BambuReports("31B");
        MergeAirduct(ambiguous, X2dAirduct, 0);
        var read = ambiguous.Observe(["fans", "chamber"]);
        AssertFan(read, "fans/2", 2, null, null, 30, true);
        Assert.Null(NullableBoolean(Payload(read, "chamber", "bambu.chamber"), "hasChamber"));
        Merge(ambiguous, """{"print":{"msg":1,"printer_type":"N6"}}""", expectChange: false);
        AssertFan(ambiguous.Observe(["fans"]), "fans/2", 2, null, null, 30, true);
    }

    [Fact]
    public void Explicit_capabilities_override_the_model_and_editability_does_not_imply_heating_hardware()
    {
        var x2d = X2dReports();
        Merge(x2d, """
            {"print":{"msg":1,"support_chamber":false,"support_chamber_temp_display":false,"support_chamber_temp_edit":false}}
            """);
        var chamber = Payload(x2d.Observe(["chamber"]), "chamber", "bambu.chamber");
        Assert.False(chamber.GetProperty("hasChamber").GetBoolean());
        Assert.False(chamber.GetProperty("supportsTemperatureDisplay").GetBoolean());
        Assert.False(chamber.GetProperty("supportsTemperatureEdit").GetBoolean());
        Assert.True(chamber.GetProperty("supportsActiveHeating").GetBoolean());

        var p2s = new BambuReports();
        Merge(p2s, """
            {"print":{"printer_type":"N7","msg":0,"support_chamber_temp_display":true,"support_chamber_temp_edit":true}}
            """);
        MergeAirduct(p2s, """{"modeCur":1}""");
        chamber = Payload(p2s.Observe(["chamber"]), "chamber", "bambu.chamber");
        Assert.True(chamber.GetProperty("supportsTemperatureDisplay").GetBoolean());
        Assert.True(chamber.GetProperty("supportsTemperatureEdit").GetBoolean());
        Assert.Equal("heating", chamber.GetProperty("mode").GetString());
        Assert.Null(NullableBoolean(chamber, "supportsActiveHeating"));
    }

    [Fact]
    public void Chamber_alone_shares_its_reported_temperature_and_mode_without_other_hardware()
    {
        var reports = X2dReports();
        Merge(reports, """
            {"print":{"msg":1,"device":{"ctc":{"info":{"temp":2621470}},"bed_temp":1441823,
                "nozzle":{"exist":1,"info":[{"id":0}]},"extruder":{"info":[{"id":0,"hnow":0,"temp":14418140}]}}}}
            """);

        var read = reports.Observe(["chamber"]);
        Assert.Equal("complete", Coverage(read, "chamber"));
        Assert.Equal(["printer", "chamber"], read.Entities.Select(entity => entity.Id), StringComparer.Ordinal);
        Assert.Equal("cooling", Payload(read, "chamber", "bambu.chamber").GetProperty("mode").GetString());
        var temperature = Payload(read, "chamber", "bambu.temperature");
        Assert.Equal(30, temperature.GetProperty("celsius").GetDouble());
        Assert.Equal(40, temperature.GetProperty("targetCelsius").GetDouble());

        var temperatures = reports.Observe(["temperatures"]);
        var chamber = Assert.Single(temperatures.Entities, entity => entity.Id == "chamber");
        Assert.Equal(["bambu.temperature", "faber.controls"], chamber.Components.Select(component => component.Type),
            StringComparer.Ordinal);
    }

    [Fact]
    public void Chamber_temperature_alone_makes_the_section_discoverable_without_implying_heating()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"chamber_temper":24,"ctt":0}}""");
        Assert.Contains("chamber", reports.Observe([]).AvailableSections, StringComparer.Ordinal);

        var read = reports.Observe(["chamber"]);
        Assert.Equal("partial", Coverage(read, "chamber"));
        Assert.Null(NullableBoolean(Payload(read, "chamber", "bambu.chamber"), "supportsActiveHeating"));
        var temperature = Payload(read, "chamber", "bambu.temperature");
        Assert.Equal(24, temperature.GetProperty("celsius").GetDouble());
        Assert.Equal(0, temperature.GetProperty("targetCelsius").GetDouble());
    }

    [Fact]
    public void Reports_override_temperature_coverage_and_chamber_components_share_one_entity()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"printer_type":"N6","device":{"bed_temp":1441823,
                "nozzle":{"exist":1,"info":[{"id":0}]},"extruder":{"info":[{"id":0,"hnow":0,"temp":14418140}]}}}}
            """);
        Assert.Equal("partial", Coverage(reports.Observe(["temperatures"]), "temperatures"));
        Merge(reports, """
            {"print":{"msg":1,"support_chamber_temp_display":false,"support_chamber_temp_edit":false}}
            """);
        Assert.Equal("complete", Coverage(reports.Observe(["temperatures"]), "temperatures"));

        Merge(reports, """
            {"print":{"msg":1,"device":{"ctc":{"info":{"temp":2621470}},"airduct":{"modeCur":1}}}}
            """);
        var combined = reports.Observe(["temperatures", "chamber", "chamber"]);
        Assert.Equal(2, combined.Sections.Length);
        var chamber = Assert.Single(combined.Entities, entity => entity.Id == "chamber");
        Assert.Equal(["bambu.temperature", "bambu.chamber", "faber.controls"],
            chamber.Components.Select(component => component.Type), StringComparer.Ordinal);
        Assert.Single(combined.Relations, relation => relation == new PrinterRelation("printer", "contains", "chamber"));
        Assert.Equal(30, Payload(combined, "chamber", "bambu.temperature").GetProperty("celsius").GetDouble());
        Assert.Equal(1, Payload(combined, "chamber", "bambu.chamber").GetProperty("modeId").GetInt32());
    }

    [Fact]
    public void Off_takes_precedence_but_does_not_replace_reported_speed()
    {
        var reports = X2dReports();
        MergeAirduct(reports, """
            {"modeList":[{"modeId":0,"ctrl":[32,160,672],"off":[160]},{"modeId":37,"ctrl":[672]}],
             "parts":[{"id":672,"state":255}]}
            """);
        var read = reports.Observe(["fans", "chamber"]);
        AssertFan(read, "fans/right", 10, "right", "auxiliary", 50, false);
        Assert.True(NullableBoolean(Payload(read, "fans/right", "bambu.fan"), "forcedOff"));
        AssertFan(read, "fans/42", 42, null, null, null, true);
        Assert.Equal("partial", Coverage(read, "fans"));
        var modes = Payload(read, "chamber", "bambu.chamber").GetProperty("modes");
        Assert.DoesNotContain("fans/right", ManualFans(modes[0]), StringComparer.Ordinal);
        Assert.Equal(37, modes[1].GetProperty("modeId").GetInt32());
        Assert.Equal(JsonValueKind.Null, modes[1].GetProperty("mode").ValueKind);
        Assert.Equal("fans/42", Assert.Single(ManualFans(modes[1])));
    }

    [Fact]
    public void Missing_and_invalid_fields_do_not_synthesize_readings_or_reset_other_parts()
    {
        var reports = X2dReports();
        MergeAirduct(reports, """{"parts":[{"id":32},{"id":160,"state":null},{"id":672}],"modeCur":null}""");
        var read = reports.Observe(["fans", "chamber"]);
        AssertFan(read, "fans/left", 2, "left", null, 30, null);
        AssertFan(read, "fans/right", 10, "right", null, null, null);
        AssertFan(read, "fans/42", 42, null, null, null, null);
        Assert.Equal("partial", Coverage(read, "fans"));
        Assert.Equal("partial", Coverage(read, "chamber"));

        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE"}}""");
        read = reports.Observe(["fans", "chamber"]);
        Assert.Equal("partial", Coverage(read, "fans"));
        Assert.Equal("partial", Coverage(read, "chamber"));
        Assert.DoesNotContain(read.Entities, entity => entity.Id.StartsWith("fans/", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Null, Payload(read, "chamber", "bambu.chamber").GetProperty("modes").ValueKind);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public void Malformed_parts_clear_speeds_but_retain_fan_identity_and_mode(string parts)
    {
        var reports = X2dReports();
        MergeAirduct(reports, """{"modeCur":1}""");
        AssertFan(reports.Observe(["fans"]), "fans/left", 2, "left", "heating", 30, false);

        MergeAirduct(reports, $$$"""{"parts":{{{parts}}}}""");
        var invalid = reports.Observe(["fans", "chamber"]);
        AssertFan(invalid, "fans/left", 2, "left", "heating", null, false);
        AssertFan(invalid, "fans/right", 10, "right", "filter", null, true);
        Assert.Equal("partial", Coverage(invalid, "fans"));
        Assert.Equal("complete", Coverage(invalid, "chamber"));

        MergeAirduct(reports, """{"parts":[{"id":32,"state":0}]}""");
        var recovered = reports.Observe(["fans"]);
        AssertFan(recovered, "fans/left", 2, "left", "heating", 0, false);
        AssertFan(recovered, "fans/right", 10, "right", "filter", null, true);
    }

    [Fact]
    public void Submode_only_delta_discovers_and_describes_the_chamber_without_a_model()
    {
        var reports = new BambuReports();
        MergeAirduct(reports, """{"subMode":1}""");

        var discovery = reports.Observe([]);
        Assert.Contains("chamber", discovery.AvailableSections, StringComparer.Ordinal);
        Assert.Equal("partial", discovery.AvailableSectionsCoverage);
        var read = reports.Observe(["chamber"]);
        Assert.Equal("partial", Coverage(read, "chamber"));
        var chamber = Payload(read, "chamber", "bambu.chamber");
        Assert.Equal(1, chamber.GetProperty("subMode").GetInt32());
        Assert.Equal(JsonValueKind.Null, chamber.GetProperty("modeId").ValueKind);
    }

    [Fact]
    public void Omitted_control_lists_describe_a_complete_automatic_mode()
    {
        var reports = X2dReports();
        MergeAirduct(reports, """{"modeList":[{"modeId":0}]}""");

        var read = reports.Observe(["fans", "chamber"]);
        Assert.Equal("complete", Coverage(read, "chamber"));
        AssertFan(read, "fans/left", 2, "left", "auxiliary", 30, false);
        Assert.False(NullableBoolean(Payload(read, "fans/left", "bambu.fan"), "forcedOff"));
        var mode = Assert.Single(Payload(read, "chamber", "bambu.chamber").GetProperty("modes").EnumerateArray());
        Assert.Empty(ManualFans(mode));
    }

    [Theory]
    [InlineData("""{"modeList":[{"modeId":0,"ctrl":[32,160],"off":[null]},false]}""")]
    [InlineData("""{"modeList":[{"modeId":0,"ctrl":null}]}""")]
    public void Malformed_control_lists_keep_speeds_but_leave_manual_control_unknown(string airduct)
    {
        var reports = X2dReports();
        MergeAirduct(reports, airduct);
        var read = reports.Observe(["fans", "chamber"]);
        AssertFan(read, "fans/left", 2, "left", "auxiliary", 30, null);
        AssertFan(read, "fans/right", 10, "right", "auxiliary", 50, null);
        Assert.Equal("complete", Coverage(read, "fans"));
        Assert.Equal("partial", Coverage(read, "chamber"));
        var mode = Assert.Single(Payload(read, "chamber", "bambu.chamber").GetProperty("modes").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, mode.GetProperty("manualFanIds").ValueKind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_missing_x2d_fan_leaves_coverage_partial_even_with_a_valid_reading(int kind)
    {
        var reports = new BambuReports("20P");
        MergeAirduct(reports, """{"parts":[{"id":32,"state":0}]}""", kind);
        var read = reports.Observe(["fans"]);
        Assert.Equal("partial", Coverage(read, "fans"));
        AssertFan(read, "fans/left", 2, "left", null, 0, null);
        Assert.DoesNotContain(read.Entities, entity => entity.Id == "fans/right");
    }

    [Fact]
    public void An_unknown_machine_with_only_status_has_partial_explicit_airduct_queries()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"gcode_state":"IDLE"}}""");
        Assert.Equal(["status"], reports.Observe([]).AvailableSections);
        var read = reports.Observe(["fans", "chamber"]);
        Assert.All(read.Sections, section => Assert.Equal("partial", section.Coverage));
        Assert.Empty(Assert.Single(read.Entities).Components);
    }

    private static BambuReports X2dReports()
    {
        var reports = new BambuReports("20P");
        MergeAirduct(reports, X2dAirduct, 0);
        return reports;
    }

    private static string Coverage(PrinterObservation observation, string section) =>
        observation.Sections.Single(result => result.Section == section).Coverage;

    private static void AssertFan(PrinterObservation observation, string id, int partId, string? position,
        string? purpose, int? speed, bool? manual)
    {
        var fan = Payload(observation, id, "bambu.fan");
        Assert.Equal(partId, fan.GetProperty("partId").GetInt32());
        Assert.Equal(position, fan.GetProperty("position").GetString());
        Assert.Equal(purpose, fan.GetProperty("purpose").GetString());
        var speedField = fan.GetProperty("speedPercent");
        Assert.Equal(speed, speedField.ValueKind == JsonValueKind.Null ? null : speedField.GetInt32());
        Assert.Equal("%", fan.GetProperty("unit").GetString());
        Assert.Equal(manual, NullableBoolean(fan, "manualControl"));
    }

    private static JsonElement Payload(PrinterObservation observation, string id, string type)
    {
        var component = Assert.Single(Assert.Single(observation.Entities, entity => entity.Id == id).Components,
            component => component.Type == type);
        Assert.Equal(1, component.SchemaVersion);
        using var json = JsonDocument.Parse(component.PayloadJson);
        return json.RootElement.Clone();
    }

    private static bool? NullableBoolean(JsonElement payload, string property)
    {
        var field = payload.GetProperty(property);
        return field.ValueKind == JsonValueKind.Null ? null : field.GetBoolean();
    }

    private static IEnumerable<string?> ManualFans(JsonElement mode) =>
        mode.GetProperty("manualFanIds").EnumerateArray().Select(fan => fan.GetString());

    private static void MergeAirduct(BambuReports reports, string airduct, int kind = 1) =>
        Merge(reports, $$$"""{"print":{"msg":{{{kind}}},"device":{"airduct":{{{airduct}}} } }}""");

    private static void Merge(BambuReports reports, string json, bool expectChange = true) =>
        Assert.Equal(expectChange, reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), ObservedAt));
}
