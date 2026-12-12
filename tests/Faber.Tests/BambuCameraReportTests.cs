using System.Buffers;
using System.Text;
using Faber.Drivers.Bambu;
using MQTTnet;

namespace Faber.Tests;

public sealed class BambuCameraReportTests
{
    private const string CameraOnly = """{"print":{"msg":0,"ipcam":{"current_liveview":4,"liveview":{"local":"rtsps"}}}}""";
    private const string Malformed = """{"print":{"msg":0,"ipcam":null}}""";

    [Theory]
    [InlineData("lights", CameraOnly)]
    [InlineData("temperatures", CameraOnly)]
    [InlineData("lights,cameras", CameraOnly)]
    [InlineData("cameras", Malformed)]
    [InlineData("", Malformed)]
    public async Task Unusable_first_report_does_not_complete_a_query(string sections, string payload)
    {
        const string serial = "01P00A000000001";
        const string code = "testcode";
        await using var printer = await BrokerPrinter.StartInterruptibleAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new MqttClientFactory().CreateMqttClient();
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", serial, code, printer.Port, [printer.Root],
            sections.Split(',', StringSplitOptions.RemoveEmptyEntries), deadline.Token, mqttClient: client);
        await printer.Request.Task.WaitAsync(deadline.Token);

        // The reader's handler runs first. Disconnect after it processed the report.
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += _ =>
        {
            processed.TrySetResult();
            return Task.CompletedTask;
        };
        await printer.ReportAsync(payload, deadline.Token);
        await processed.Task.WaitAsync(deadline.Token);
        await printer.StopAsync();

        var error = await Assert.ThrowsAsync<IOException>(() => read);
        Assert.Contains("断开", error.Message);
    }

    [Theory]
    [InlineData(Malformed)]
    [InlineData("""{"print":{"msg":1,"ipcam":[]}}""")]
    [InlineData("""{"print":{"msg":0,"gcode_state":"IDLE"}}""")]
    public void Losing_a_source_invalidates_an_active_camera(string change)
    {
        var reports = new BambuReports();
        Assert.True(Merge(CameraOnly));
        string id = reports.Cameras.Select(null, false, "bench");
        Assert.True(Merge(change));
        Assert.Throws<IOException>(() => reports.Cameras.Select(id, false, "bench"));

        bool Merge(string payload) =>
            reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload)), DateTimeOffset.UtcNow);
    }
}
