using System.Buffers;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuDiscoveryTests
{
    private static readonly DateTimeOffset FirstReport = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static readonly string[] ReportSections =
        ["status", "toolheads", "feeders", "temperatures", "fans", "chamber", "lights", "motion", "errors", "cameras"];

    internal static readonly string[] X2dSections = [.. ReportSections, "storage", "print-options"];

    [Fact]
    public void X2D_discovers_report_and_job_sections_and_projects_each_report_section()
    {
        var reports = new BambuReports();
        Merge(reports, """
            {"print":{"msg":0,"printer_type":"N6","gcode_state":"IDLE",
             "ipcam":{"support_liveview_cams":[4],"current_liveview":4,"rtsp_url":"disable"},
             "bed_temper":34,"bed_target_temper":36,"print_error":0,"mc_print_error_code":0,"hms":[],
             "home_flag":7,"lights_report":[{"node":"chamber_light","mode":"on"}],
             "device":{"nozzle":{"exist":1,"info":[{"id":0}]},
                       "airduct":{"parts":[{"id":16,"state":12},{"id":32,"state":286},{"id":160,"state":50},{"id":48,"state":0}],
                                  "modeCur":0,"modeList":[{"modeId":0,"ctrl":[16,32,160,48]}]}},
             "ams":{"ams_exist_bits":"1","tray_exist_bits":"1","ams":[{"id":"0","tray":[{"id":"0","tray_type":"PETG"}]}]}}}
            """, FirstReport);

        var discovery = reports.Observe([]);
        Assert.Equal(X2dSections, discovery.AvailableSections);
        Assert.Equal("complete", discovery.AvailableSectionsCoverage);
        Assert.Empty(discovery.Sections);
        Assert.Empty(discovery.Relations);
        Assert.Empty(Assert.Single(discovery.Entities).Components);

        string[][] expectedComponents =
        [
            ["faber.print-status"],
            ["bambu.nozzle", "faber.nozzle", "faber.toolhead"],
            ["faber.filament-feeder", "faber.filament-slot"],
            ["bambu.temperature", "faber.controls", "faber.nozzle", "faber.toolhead"],
            ["bambu.fan", "faber.controls"],
            ["bambu.chamber", "faber.controls"],
            ["bambu.light", "faber.controls"],
            ["bambu.axis", "bambu.motion", "faber.controls"],
            ["bambu.errors"],
            ["faber.camera"],
        ];
        Assert.Equal(ReportSections.Length, expectedComponents.Length);
        foreach (var (section, expected) in ReportSections.Zip(expectedComponents))
        {
            var observation = reports.Observe([section]);
            var result = Assert.Single(observation.Sections);
            Assert.Equal(section, result.Section, StringComparer.Ordinal);
            Assert.NotEqual("unsupported", result.Coverage, StringComparer.Ordinal);
            Assert.Empty(observation.AvailableSections);
            var types = observation.Entities.SelectMany(entity => entity.Components).Select(component => component.Type);
            Assert.Equal(expected, types.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        }
    }

    [Theory]
    [InlineData("N6", true)]
    [InlineData("unknown", false)]
    public void Only_a_known_camera_model_can_discover_cameras_without_a_report(string model, bool known)
    {
        var reports = new BambuReports();
        Merge(reports, $$$"""{"print":{"msg":0,"printer_type":"{{{model}}}","gcode_state":"IDLE"}}""", FirstReport);
        var discovery = reports.Observe([]);
        Assert.Equal(known, discovery.AvailableSections.Contains("cameras", StringComparer.Ordinal));
        Assert.Equal(known ? "complete" : "partial", discovery.AvailableSectionsCoverage);

        var details = reports.Observe(["cameras"]);
        Assert.Equal(new SectionResult("cameras", "partial"), Assert.Single(details.Sections));
        Assert.Equal("printer", Assert.Single(details.Entities).Id);
        Assert.Empty(details.Relations);
    }

    [Fact]
    public void Discovers_errors_on_an_unknown_model_only_with_evidence()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"hms":{}}}""", FirstReport);
        Assert.Equal("status", Assert.Single(reports.Observe([]).AvailableSections));

        Merge(reports, """{"print":{"msg":1,"hms":[]}}""", FirstReport.AddSeconds(1));
        var discovery = reports.Observe([]);
        Assert.Equal(["status", "errors"], discovery.AvailableSections);
        Assert.Equal("partial", discovery.AvailableSectionsCoverage);
        Assert.Empty(Assert.Single(discovery.Entities).Components);
    }

    [Theory]
    [InlineData("""{"print":{}}""")]
    [InlineData("""{"print":{"command":"push_status","msg":0,"sequence_id":"0"}}""")]
    [InlineData("""{"print":{"command":"push_status","sequence_id":"0"}}""")]
    [InlineData("""{"print":{"msg":0,"device":{"unknown":{}}}}""")]
    [InlineData("""{"print":{"msg":0,"printer_type":"N6"}}""")]
    public void IgnoresEmptyEnvelopes(string json)
    {
        var reports = new BambuReports();
        Merge(reports, json, FirstReport);

        Assert.Null(reports.Latest);
        Assert.False(reports.HasFullReport);
    }

    [Fact]
    public void Empty_full_envelope_keeps_the_live_baseline()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"gcode_state":"PAUSE","mc_percent":42}}""", FirstReport);
        Merge(reports, """{"print":{"command":"push_status","msg":0,"sequence_id":"0"}}""", FirstReport.AddSeconds(1));

        Assert.Equal("PAUSE", reports.Latest?.State);
        Assert.Equal(42, reports.Latest?.ProgressPercent);
        Assert.Equal(FirstReport, reports.Latest?.ObservedAt);
        Assert.False(reports.HasFullReport);
    }

    [Fact]
    public void Unknown_model_with_only_a_status_delta_discovers_status()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"gcode_state":"IDLE"}}""", FirstReport);

        var observation = reports.Observe([]);
        Assert.Equal("status", Assert.Single(observation.AvailableSections));
        Assert.Equal("partial", observation.AvailableSectionsCoverage);
        Assert.Empty(observation.Sections);
        Assert.Empty(Assert.Single(observation.Entities).Components);

        var details = reports.Observe(["toolheads", "feeders", "vendor.missing"]);
        Assert.All(details.Sections, section => Assert.Equal("unsupported", section.Coverage));
    }

    [Fact]
    public void Unknown_model_can_discover_hardware_reported_by_a_full_frame()
    {
        var reports = new BambuReports();
        Merge(reports, BambuComponentsTests.DualAms, FirstReport);

        var discovery = reports.Observe([]);
        Assert.Equal(["status", "toolheads", "feeders", "temperatures"], discovery.AvailableSections);
        Assert.Equal("partial", discovery.AvailableSectionsCoverage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Model_metadata_is_retained_independently_of_the_status_baseline(bool metadataFirst)
    {
        const string model = """{"print":{"msg":0,"printer_type":"N6"}}""";
        const string full = """{"print":{"msg":0,"gcode_state":"IDLE"}}""";
        var reports = new BambuReports();
        Merge(reports, metadataFirst ? model : full, FirstReport);
        Merge(reports, metadataFirst ? full : model, FirstReport.AddSeconds(1));

        var discovery = reports.Observe([]);
        Assert.Contains("toolheads", discovery.AvailableSections, StringComparer.Ordinal);
        Assert.Contains("feeders", discovery.AvailableSections, StringComparer.Ordinal);
        Assert.Equal("complete", discovery.AvailableSectionsCoverage);
        Assert.Equal("IDLE", reports.Latest?.State);
        Assert.Equal(metadataFirst ? FirstReport.AddSeconds(1) : FirstReport, reports.Latest?.ObservedAt);

        var details = reports.Observe(["toolheads", "feeders", "vendor.missing"]);
        Assert.Collection(details.Sections,
            section => Assert.Equal("partial", section.Coverage),
            section => Assert.Equal("partial", section.Coverage),
            section => Assert.Equal("unsupported", section.Coverage));
    }

    [Theory]
    [InlineData("N6-V2")]
    [InlineData("N7")]
    [InlineData("unknown-model")]
    public void Applies_reported_type_with_the_connected_prefix(string printerType)
    {
        var reports = new BambuReports("20P000000000001");
        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE"}}""", FirstReport);
        Assert.Equal("complete", reports.Observe([]).AvailableSectionsCoverage);
        Merge(reports, $$$"""{"print":{"msg":1,"printer_type":"{{{printerType}}}"}}""", FirstReport.AddSeconds(1));

        var discovery = reports.Observe([]);
        if (printerType == "N6-V2")
        {
            Assert.Equal("complete", discovery.AvailableSectionsCoverage);
            Assert.Contains("toolheads", discovery.AvailableSections, StringComparer.Ordinal);
        }
        else
        {
            Assert.Equal("partial", discovery.AvailableSectionsCoverage);
            Assert.Equal("status", Assert.Single(discovery.AvailableSections));
        }
        Assert.Equal("IDLE", reports.Latest?.State);
        Assert.Equal(FirstReport, reports.Latest?.ObservedAt);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("\"  \"")]
    [InlineData("null")]
    public void Invalid_type_disables_prefix_capabilities_until_a_valid_type_arrives(string type)
    {
        var reports = new BambuReports("20P");
        Merge(reports, $$$"""{"print":{"msg":0,"printer_type":{{{type}}},"gcode_state":"IDLE"}}""", FirstReport);
        var generic = reports.Observe([]);
        Assert.Equal("status", Assert.Single(generic.AvailableSections));
        Assert.Equal("partial", generic.AvailableSectionsCoverage);
        Assert.Single(reports.Observe(["chamber"]).Entities);

        Merge(reports, """{"print":{"msg":1,"mc_percent":10}}""", FirstReport.AddSeconds(1));
        Assert.Equal("status", Assert.Single(reports.Observe([]).AvailableSections));
        Merge(reports, """{"print":{"msg":1,"printer_type":"N6"}}""", FirstReport.AddSeconds(2));
        Assert.Equal(X2dSections, reports.Observe([]).AvailableSections);
        Assert.Equal("complete", reports.Observe([]).AvailableSectionsCoverage);
    }

    [Fact]
    public void Malformed_hms_counts_as_a_report_without_a_task_state()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"hms":{}}}""", FirstReport);

        Assert.NotNull(reports.Latest);
        Assert.Null(reports.Latest.State);
        Assert.False(reports.HasFullReport);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"msg\":0", true)]
    [InlineData(",\"msg\":1", false)]
    [InlineData(",\"msg\":\"invalid\"", false)]
    public void Distinguishes_full_delta_and_legacy_reports(string messageField, bool full)
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":1,"mc_percent":42}}""", FirstReport);
        Merge(reports, $$$"""{"print":{"command":"push_status","gcode_state":"IDLE"{{{messageField}}}}}""",
            FirstReport.AddSeconds(1));

        Assert.Equal(full, reports.HasFullReport);
        Assert.Equal(full ? null : 42, reports.Latest?.ProgressPercent);
    }

    private static void Merge(BambuReports reports, string json, DateTimeOffset observedAt) =>
        reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), observedAt);
}
