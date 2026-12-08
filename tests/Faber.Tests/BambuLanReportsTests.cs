using System.Buffers;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Sdk;
using Xunit;

namespace Faber.Tests;

public sealed class BambuLanReportsTests
{
    private readonly BambuReports reports = new();
    private readonly DateTimeOffset firstReport = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Combines_incremental_fields_and_parses_numeric_strings()
    {
        Merge("""{"print":{"command":"push_status","msg":1,"mc_percent":"32","gcode_file":"plate.gcode","nozzle_temper":212.5}}""");
        Assert.Null(reports.Latest?.State);

        Merge("""{"print":{"command":"push_status","msg":1,"gcode_state":"RUNNING","subtask_name":"bracket","layer_num":"4","total_layer_num":19,"mc_remaining_time":"12","bed_temper":"59.25"}}""", 1);

        Assert.False(reports.HasFullReport);
        Assert.Equal(new PrinterSnapshot("RUNNING", "bracket", 32, 4, 19, 12, 212.5, 59.25, firstReport.AddSeconds(1)), reports.Latest);
    }

    [Fact]
    public void Fresh_full_report_drops_old_job_and_accepts_missing_idle_fields()
    {
        Merge("""{"print":{"msg":1,"subtask_name":"old job","mc_percent":83,"nozzle_temper":200}}""");
        Merge("""{"print":{"command":"push_status","msg":0,"gcode_state":"IDLE","bed_temper":30}}""", 2);

        Assert.True(reports.HasFullReport);
        Assert.Equal(new PrinterSnapshot("IDLE", null, null, null, null, null, null, 30, firstReport.AddSeconds(2)), reports.Latest);
    }

    [Fact]
    public void Uses_file_name_when_subtask_empty_and_leaves_invalid_readings_unknown()
    {
        Merge("""{"print":{"msg":0,"gcode_state":"PREPARE","subtask_name":"","gcode_file":"cube.gcode","mc_percent":"-1","layer_num":-1,"mc_remaining_time":"4294967295","nozzle_temper":"NaN"}}""");

        Assert.True(reports.HasFullReport);
        Assert.Equal(new PrinterSnapshot("PREPARE", "cube.gcode", null, null, null, null, null, null, firstReport), reports.Latest);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"info":{"gcode_state":"RUNNING"}}""")]
    [InlineData("""{"print":{"command":"project_file","gcode_file":"another.gcode","gcode_state":"FAILED"}}""")]
    public void Ignores_malformed_messages_and_other_command_responses(string payload)
    {
        Merge("""{"print":{"gcode_state":"RUNNING","mc_percent":20}}""");
        var original = reports.Latest;
        Merge(payload, 3);
        Assert.Equal(original, reports.Latest);
    }

    private void Merge(string json, int seconds = 0) =>
        reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), firstReport.AddSeconds(seconds));
}
