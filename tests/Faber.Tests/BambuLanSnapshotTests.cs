using Faber.Drivers.Bambu;
using Xunit;

namespace Faber.Tests;

public sealed class BambuLanSnapshotTests
{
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
}
