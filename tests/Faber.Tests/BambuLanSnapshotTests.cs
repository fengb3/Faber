using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuLanSnapshotTests
{
    [Theory]
    [InlineData(0, "complete")]
    [InlineData(1, "partial")]
    public async Task Discovers_X2D_sections_without_projecting_components(int msg, string coverage)
    {
        const string serial = "20P000000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", serial, code, printer.Port, [printer.Root],
            [], deadline.Token);
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync($$$$"""
            {"print":{"msg":{{{{msg}}}},"device":{"nozzle":{"exist":1,"info":[{"id":0}]}},
              "ams":{"ams_exist_bits":"0","ams":[]}}}
            """, deadline.Token);

        var observation = await read;
        Assert.Equal(BambuDiscoveryTests.X2dSections, observation.AvailableSections);
        Assert.Equal(coverage, observation.AvailableSectionsCoverage);
        Assert.Empty(observation.Sections);
        Assert.Empty(observation.Relations);
        var root = Assert.Single(observation.Entities);
        Assert.Equal("printer", root.Id);
        Assert.Empty(root.Components);
    }

    [Fact]
    public async Task Does_not_lose_last_live_status_to_a_later_report_without_state()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var read = BambuLanReader.ReadAsync("127.0.0.1", serial, code, printer.Port, [printer.Root], deadline.Token);
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":1,"gcode_state":"PAUSE","mc_percent":40}}""", deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":0,"bed_temper":51}}""", deadline.Token);
        Assert.Equal("PAUSE", (await read).State);
    }

    [Fact]
    public async Task Reads_components_over_mqtt_even_without_a_print_state()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", serial, code, printer.Port, [printer.Root],
            ["toolheads", "feeders"], deadline.Token);
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync(BambuComponentsTests.DualAms.Replace("\"gcode_state\":\"RUNNING\",", ""), deadline.Token);
        var observation = await read;
        Assert.Equal(14, observation.Entities.Length);
        Assert.Contains(observation.Relations, r => r.From == "ams-1" && r.Kind == "feeds" && r.To == "nozzle-1");
    }
    [Fact]
    public async Task Prefers_full_pushall_reply_when_a_routine_delta_arrives_first()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = BambuLanReader.ReadAsync("127.0.0.1", serial, code, printer.Port, [printer.Root], deadline.Token);
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync("""{"print":{"command":"push_status","msg":1,"gcode_state":"RUNNING","mc_percent":15}}""", deadline.Token);
        await printer.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","mc_percent":16,"nozzle_temper":213}}""", deadline.Token);

        var snapshot = await read;
        Assert.Equal(16, snapshot.ProgressPercent);
        Assert.Equal(213d, snapshot.NozzleCelsius);
    }

    [Fact]
    public async Task Reads_legacy_push_status_without_a_percentage()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = BambuLanReader.ReadAsync("127.0.0.1", serial, code, printer.Port, [printer.Root],
            deadline.Token, TimeSpan.FromSeconds(2));
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync("""{"print":{"command":"push_status","gcode_state":"PREPARE","bed_temper":51}}""", deadline.Token);

        var snapshot = await read;
        Assert.Equal("PREPARE", snapshot.State);
        Assert.Null(snapshot.ProgressPercent);
        Assert.Equal(51d, snapshot.BedCelsius);
    }

    [Fact]
    public async Task Reads_errors_without_task_state_and_a_new_connection_has_no_baseline()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = await ReadErrorsAsync(serial, code,
            """{"print":{"msg":0,"print_error":-42,"hms":[{"attr":1,"code":2}],"serial":"unrelated-data"}}""", deadline.Token);

        var active = BambuErrorsTests.Source(first, "print_error");
        Assert.Equal("active", active.GetProperty("state").GetString());
        Assert.Equal(-42, Assert.Single(active.GetProperty("active").EnumerateArray()).GetProperty("code").GetInt32());
        Assert.Equal("active", BambuErrorsTests.Source(first, "hms").GetProperty("state").GetString());
        AssertSanitized(Assert.Single(Assert.Single(first.Entities).Components).PayloadJson, serial, code);
        Assert.DoesNotContain("unrelated-data", Assert.Single(Assert.Single(first.Entities).Components).PayloadJson);

        var next = await ReadErrorsAsync(serial, code, """{"print":{"msg":0,"print_error":0}}""", deadline.Token);
        var clear = BambuErrorsTests.Source(next, "print_error");
        Assert.Equal("clear", clear.GetProperty("state").GetString());
        Assert.Empty(clear.GetProperty("active").EnumerateArray());
        Assert.Empty(clear.GetProperty("cleared").EnumerateArray());
        var unknown = BambuErrorsTests.Source(next, "hms");
        Assert.Equal("unknown", unknown.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("observedAt").ValueKind);
        Assert.Empty(unknown.GetProperty("cleared").EnumerateArray());
    }

    private static async Task<PrinterObservation> ReadErrorsAsync(string serial, string code, string payload, CancellationToken cancellationToken)
    {
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", serial, code, printer.Port, [printer.Root],
            ["errors"], cancellationToken);
        await printer.Request.Task.WaitAsync(cancellationToken);
        await printer.ReportAsync(payload, cancellationToken);
        return await read;
    }

    private static void AssertSanitized(string payload, string serial, string code)
    {
        Assert.DoesNotContain(serial, payload);
        Assert.DoesNotContain(code, payload);
    }
}
