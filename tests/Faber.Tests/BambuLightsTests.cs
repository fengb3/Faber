using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuLightsTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Preserves_modes_and_stable_node_ids_when_one_light_changes()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"lights_report":[
                {"node":"chamber_light","mode":"flashing"},
                {"node":"other_light","mode":"future-mode"}
            ]}}
            """);

        var discovery = reports.Observe([]);
        Assert.Equal(["status", "lights"], discovery.AvailableSections);
        Assert.Empty(Assert.Single(discovery.Entities).Components);

        var observation = reports.Observe(["lights"]);
        Assert.Equal("complete", Assert.Single(observation.Sections).Coverage);
        AssertLight(observation, "chamber_light", "chamber", "flashing");
        AssertLight(observation, "other_light", null, "future-mode");

        Merge(reports, """{"print":{"msg":1,"lights_report":[{"node":"chamber_light","mode":"off"}]}}""");
        observation = reports.Observe(["lights"]);
        Assert.Equal("complete", Assert.Single(observation.Sections).Coverage);
        AssertLight(observation, "chamber_light", "chamber", "off");
        AssertLight(observation, "other_light", null, "future-mode");

        Merge(reports, """{"print":{"msg":1,"gcode_state":"IDLE"}}""");
        observation = reports.Observe(["lights"]);
        Assert.Equal("complete", Assert.Single(observation.Sections).Coverage);
        AssertLight(observation, "chamber_light", "chamber", "off");
        AssertLight(observation, "other_light", null, "future-mode");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Explicit_empty_list_clears_reported_lights(int kind)
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"lights_report":[{"node":"chamber_light","mode":"on"}]}}""");
        Merge(reports, $$$"""{"print":{"msg":{{{kind}}},"lights_report":[]}}""");

        var observation = reports.Observe(["lights"]);
        Assert.Equal("complete", Assert.Single(observation.Sections).Coverage);
        Assert.Equal("printer", Assert.Single(observation.Entities).Id);
        Assert.Contains("lights", reports.Observe([]).AvailableSections, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public void Non_array_delta_makes_known_light_modes_unknown(string list)
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"lights_report":[
                {"node":"chamber_light","mode":"on"},
                {"node":"other_light","mode":"off"}
            ]}}
            """);
        Merge(reports, $$$"""{"print":{"msg":1,"lights_report":{{{list}}}}}""");

        var observation = reports.Observe(["lights"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        AssertLight(observation, "chamber_light", "chamber", null);
        AssertLight(observation, "other_light", null, null);
    }

    [Fact]
    public void Omitted_full_list_resets_coverage_and_entities()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"lights_report":[{"node":"chamber_light","mode":"on"}]}}""");
        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE"}}""");

        var observation = reports.Observe(["lights"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        Assert.Equal("printer", Assert.Single(observation.Entities).Id);
        Assert.Equal("status", Assert.Single(reports.Observe([]).AvailableSections));
    }

    [Fact]
    public void Delta_without_a_baseline_exposes_known_lights_with_partial_coverage()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"lights_report":[{"node":"chamber_light","mode":"on"}]}}""");

        var observation = reports.Observe(["lights"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        AssertLight(observation, "chamber_light", "chamber", "on");
    }

    [Fact]
    public void Explicit_invalid_mode_is_unknown_and_other_lights_keep_their_modes()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"lights_report":[
                {"node":"chamber_light","mode":"on"},
                {"node":"other_light","mode":"off"}
            ]}}
            """);
        Merge(reports, """
            {"print":{"msg":1,"lights_report":[{},{"node":"chamber_light","mode":false}]}}
            """);

        var observation = reports.Observe(["lights"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        AssertLight(observation, "chamber_light", "chamber", null);
        AssertLight(observation, "other_light", null, "off");
    }

    [Fact]
    public void X2d_discovers_lights_and_motion_when_they_are_omitted_from_the_report()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"printer_type":"N6","gcode_state":"IDLE"}}""");

        var discovery = reports.Observe([]);
        Assert.Equal("complete", discovery.AvailableSectionsCoverage);
        Assert.Contains("lights", discovery.AvailableSections, StringComparer.Ordinal);
        Assert.Contains("motion", discovery.AvailableSections, StringComparer.Ordinal);
        Assert.Empty(Assert.Single(discovery.Entities).Components);

        var details = reports.Observe(["lights", "motion"]);
        Assert.All(details.Sections, section => Assert.Equal("partial", section.Coverage));
    }

    private static void AssertLight(PrinterObservation observation, string node, string? purpose, string? mode)
    {
        string id = "lights/" + node;
        var component = Assert.Single(Assert.Single(observation.Entities, entity => entity.Id == id).Components);
        Assert.Equal("bambu.light", component.Type);
        Assert.Equal(1, component.SchemaVersion);
        using var json = JsonDocument.Parse(component.PayloadJson);
        Assert.Equal(node, json.RootElement.GetProperty("node").GetString());
        Assert.Equal(purpose, json.RootElement.GetProperty("purpose").GetString());
        Assert.Equal(mode, json.RootElement.GetProperty("mode").GetString());
    }

    private static void Merge(BambuReports reports, string json) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), ObservedAt));
}
