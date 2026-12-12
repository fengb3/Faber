using System.Buffers;
using System.Text;
using Faber.Drivers.Bambu;

namespace Faber.Tests;

public sealed class BambuDiscoveryTests
{
    private static readonly DateTimeOffset FirstReport = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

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
