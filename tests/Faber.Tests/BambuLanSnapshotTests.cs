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
    public async Task Camera_only_reports_satisfy_camera_queries_but_do_not_supply_a_task_state()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        const string camera = """{"print":{"msg":0,"ipcam":{"rtsp_url":"disable"}}}""";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", serial, code, printer.Port, [printer.Root],
            ["cameras"], deadline.Token, TimeSpan.FromSeconds(4));
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync(camera, deadline.Token);
        var observation = await read;
        Assert.Equal(new SectionResult("cameras", "partial"), Assert.Single(observation.Sections));
        Assert.Equal(new PrinterRelation("printer", "contains", "cameras/default"), Assert.Single(observation.Relations));

        await using var second = await BrokerPrinter.StartAsync(serial, code);
        var status = BambuLanReader.ReadObservationAsync("127.0.0.1", serial, code, second.Port, [second.Root],
            ["status"], deadline.Token);
        await second.Request.Task.WaitAsync(deadline.Token);
        await second.ReportAsync(camera, deadline.Token);
        await second.ReportAsync("""{"print":{"msg":0,"gcode_state":"IDLE"}}""", deadline.Token);
        Assert.Equal(new SectionResult("status", "complete"), Assert.Single((await status).Sections));
    }

    [Theory]
    [InlineData("""{"print":{"msg":0,"bed_temper":51}}""")]
    [InlineData("""{"print":{"command":"push_status","msg":0}}""")]
    [InlineData("""{"print":{"msg":0,"gcode_state":42,"mc_percent":-1}}""")]
    [InlineData("""{"print":{"command":"push_status","msg":0,"gcode_state":""")]
    public async Task Does_not_lose_last_live_status_to_a_later_report_without_state(string replacement)
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var read = BambuLanReader.ReadAsync("127.0.0.1", serial, code, printer.Port, [printer.Root], deadline.Token);
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":1,"gcode_state":"PAUSE","mc_percent":40}}""", deadline.Token);
        await printer.ReportAsync(replacement, deadline.Token);
        var snapshot = await read;
        Assert.Equal("PAUSE", snapshot.State);
        Assert.Equal(40, snapshot.ProgressPercent);
        Assert.Null(snapshot.BedCelsius);
    }

    [Fact]
    public async Task Partial_readings_are_scoped_to_one_request_and_can_be_replaced_by_complete_status()
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var first = BambuLanReader.ReadAsync("127.0.0.1", serial, code, printer.Port, [printer.Root], deadline.Token);
        await printer.Request.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":1,"mc_percent":11,"layer_num":2}}""", deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":0,"gcode_state":"RUNNING","mc_percent":53,"total_layer_num":40}}""", deadline.Token);
        var complete = await first;
        Assert.Equal("RUNNING", complete.State);
        Assert.Equal(53, complete.ProgressPercent);
        Assert.Equal(40, complete.TotalLayers);
        Assert.Null(complete.Layer);

        var second = BambuLanReader.ReadAsync("127.0.0.1", serial, code, printer.Port, [printer.Root], deadline.Token);
        await printer.SecondRequest.Task.WaitAsync(deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":0,"mc_percent":-1}}""", deadline.Token);
        await printer.ReportAsync("""{"print":{"msg":1,"mc_percent":0}}""", deadline.Token);
        // The failed baseline must not close the two-second window on the first usable delta.
        await Assert.ThrowsAsync<TimeoutException>(() => second.WaitAsync(TimeSpan.FromMilliseconds(250), deadline.Token));
        await printer.ReportAsync("""{"print":{"msg":1,"layer_num":3}}""", deadline.Token);
        var partial = await second;
        Assert.Equal(3, partial.Layer);
        Assert.Null(partial.State);
        Assert.Null(partial.TotalLayers);
        Assert.Equal(0, partial.ProgressPercent);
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
