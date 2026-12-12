using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Tests;

public sealed class BrokerReaderTests
{
    private const string DeviceId = "01P00A000000001";
    private const string AccessCode = "testcode";
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task Authenticates_and_requests_a_live_snapshot_for_the_registered_serial()
    {
        await using var printer = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(TestLimit);
        await printer.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"FINISH","mc_percent":100}}""", deadline.Token, retain: true);
        var startedAt = DateTimeOffset.UtcNow;
        var read = BambuLanReader.ReadAsync("127.0.0.1", DeviceId, AccessCode, printer.Port, [printer.Root], deadline.Token);

        var request = await WaitForRequest(printer, read, deadline.Token);
        Assert.Equal($"device/{DeviceId}/report", await printer.Subscription.Task.WaitAsync(deadline.Token));
        Assert.Equal($"device/{DeviceId}/request", request.Topic);
        using var payload = JsonDocument.Parse(request.Payload);
        Assert.Equal("pushall", payload.RootElement.GetProperty("pushing").GetProperty("command").GetString());
        Assert.False(request.Retain);

        await printer.ReportAsync("""{"print":{"command":"push_status","msg":1,"sequence_id":"654","subtask_name":"bracket","nozzle_temper":217.5,"bed_temper":59.25,"layer_num":17,"total_layer_num":63}}""", deadline.Token);
        await printer.ReportAsync("""{"print":{"command":"push_status","msg":1,"sequence_id":"655","gcode_state":"RUNNING","mc_percent":27,"mc_remaining_time":35}}""", deadline.Token);

        var snapshot = await read;
        Assert.InRange(snapshot.ObservedAt, startedAt, DateTimeOffset.UtcNow);
        Assert.Equal(new PrinterSnapshot("RUNNING", "bracket", 27, 17, 63, 35, 217.5, 59.25, snapshot.ObservedAt), snapshot);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Certificate_failure_prevents_the_broker_from_receiving_credentials(bool wrongSerial)
    {
        var certificateName = wrongSerial ? "01P00A000000002" : DeviceId;
        await using var printer = await BrokerPrinter.StartAsync(certificateName, AccessCode);
        using var unrelatedRoot = BrokerPrinter.CreateRoot();
        X509Certificate2Collection trustedRoots = [wrongSerial ? printer.Root : unrelatedRoot];
        using var deadline = new CancellationTokenSource(TestLimit);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            BambuLanReader.ReadAsync("127.0.0.1", DeviceId, AccessCode, printer.Port, trustedRoots, deadline.Token));

        Assert.False(printer.ReceivedConnect);
        Assert.Contains("证书", error.Message);
        Assert.DoesNotContain(AccessCode, error.ToString());
    }

    [Fact]
    public async Task Rejected_access_code_stops_before_subscription()
    {
        await using var printer = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        const string wrongCode = "bad-code";
        using var deadline = new CancellationTokenSource(TestLimit);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            BambuLanReader.ReadObservationAsync("127.0.0.1", DeviceId, wrongCode, printer.Port, [printer.Root],
                ["errors"], deadline.Token));

        Assert.True(printer.ReceivedConnect);
        Assert.False(printer.Subscription.Task.IsCompleted);
        Assert.False(printer.Request.Task.IsCompleted);
        Assert.Contains("访问码", error.Message);
        AssertRedacted(error, wrongCode);
    }

    [Fact]
    public async Task Silent_printer_expires_after_requesting_status()
    {
        await using var printer = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(TestLimit);

        var read = BambuLanReader.ReadAsync("127.0.0.1", DeviceId, AccessCode, printer.Port, [printer.Root],
            deadline.Token, TimeSpan.FromSeconds(5));
        await WaitForRequest(printer, read, deadline.Token);

        await Assert.ThrowsAsync<TimeoutException>(() => read);
    }

    [Fact]
    public async Task Error_query_after_an_empty_envelope_fails_on_disconnect()
    {
        await using var printer = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(TestLimit);
        using var relayStop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        using var mqttClient = new MqttClientFactory().CreateMqttClient();
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", DeviceId, AccessCode, ((IPEndPoint)relay.LocalEndpoint).Port,
            [printer.Root], ["errors"], deadline.Token, mqttClient: mqttClient);

        using var readerConnection = await relay.AcceptTcpClientAsync(deadline.Token);
        using var brokerConnection = new TcpClient();
        await brokerConnection.ConnectAsync(IPAddress.Loopback, printer.Port, deadline.Token);
        var readerStream = readerConnection.GetStream();
        var brokerStream = brokerConnection.GetStream();
        var toPrinter = readerStream.CopyToAsync(brokerStream, relayStop.Token);
        var toReader = brokerStream.CopyToAsync(readerStream, relayStop.Token);
        try
        {
            await WaitForRequest(printer, read, deadline.Token);
            var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The driver subscribed before requesting status, so its handler runs first.
            mqttClient.ApplicationMessageReceivedAsync += _ =>
            {
                processed.TrySetResult();
                return Task.CompletedTask;
            };
            await printer.ReportAsync("""{"print":{"command":"push_status","msg":0,"sequence_id":"0"}}""", deadline.Token);
            await processed.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            await relayStop.CancelAsync();
            try
            {
                await Task.WhenAll(toPrinter, toReader);
            }
            catch (OperationCanceledException) when (relayStop.IsCancellationRequested)
            {
                // The forwarding tasks may still be waiting for more traffic.
            }
        }

        // Abort the TLS connection by resetting the socket owned by the relay.
        readerConnection.Client.LingerState = new LingerOption(true, 0);
        readerConnection.Client.Close(0);

        var error = await Assert.ThrowsAsync<IOException>(() => read);
        Assert.Contains("断开", error.Message);
        AssertRedacted(error, AccessCode);
    }

    [Fact]
    public async Task Error_query_times_out_after_requesting_status_without_a_report()
    {
        await using var printer = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(TestLimit);
        var read = BambuLanReader.ReadObservationAsync("127.0.0.1", DeviceId, AccessCode, printer.Port, [printer.Root],
            ["errors"], deadline.Token, TimeSpan.FromSeconds(5));
        await WaitForRequest(printer, read, deadline.Token);
        await printer.ReportAsync("""{"print":{"command":"push_status","msg":0,"sequence_id":"0"}}""", deadline.Token);

        var error = await Assert.ThrowsAsync<TimeoutException>(() => read);
        Assert.Contains("超时", error.Message);
        AssertRedacted(error, AccessCode);
    }

    private static void AssertRedacted(Exception error, string code)
    {
        Assert.DoesNotContain(code, error.ToString());
        Assert.DoesNotContain(DeviceId, error.ToString());
    }

    [Fact]
    public async Task Caller_can_cancel_while_waiting_for_the_printer_report()
    {
        await using var printer = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(TestLimit);
        using var caller = new CancellationTokenSource();
        var read = BambuLanReader.ReadAsync("127.0.0.1", DeviceId, AccessCode, printer.Port, [printer.Root], caller.Token);
        await WaitForRequest(printer, read, deadline.Token);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TestLimit));
    }

    private static async Task<MQTTnet.MqttApplicationMessage> WaitForRequest(BrokerPrinter printer, Task read, CancellationToken token)
    {
        if (await Task.WhenAny(read, printer.Request.Task).WaitAsync(token) == read)
        {
            await read;
            Assert.Fail("The reader returned before it requested printer status.");
        }
        return await printer.Request.Task;
    }
}
