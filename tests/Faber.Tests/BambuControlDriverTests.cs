using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Tests;

public sealed class BambuControlDriverTests
{
    private const string DeviceId = "20P00A000000001";
    private const string AccessCode = "fake-1234";
    private const string Idle = """
        {"print":{"command":"push_status","msg":0,"gcode_state":"IDLE","home_flag":7,"fun":"C000000000",
        "lights_report":[{"node":"chamber_light","mode":"off"}],"device":{"ctc":{"info":{"temp":20}},
        "airduct":{"modeCur":1,"modeList":[{"modeId":0},{"modeId":1}]}}}}
        """;
    private static readonly PrinterControlRequest Jog = new("invoke", "motion/z", "jog", "1", "deltaMm");
    private static readonly PrinterControlRequest Light = new("set", "lights/chamber_light", "mode", "on");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Authentication_failure_reports_the_phase_without_sending_or_exposing_credentials()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, "wrong");
        using var deadline = new CancellationTokenSource(Limit);
        var result = await Driver(broker).ExecuteAsync(Jog, deadline.Token);
        Assert.Equal("notSent", result.Outcome);
        Assert.Equal("transport", result.Source);
        Assert.Contains("拒绝登录", result.Message);
        Assert.DoesNotContain(AccessCode, result.Message);
        Assert.DoesNotContain(DeviceId, result.Message);
        Assert.Equal(0, broker.RequestCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Busy_printer_prevents_jog_and_mode_switch(bool jog)
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var request = jog ? Jog : new PrinterControlRequest("set", "chamber", "mode", "cooling");
        // A persisted idle baseline must never unblock a command.
        await broker.ReportAsync(Idle, token, retain: true);
        var operation = Driver(broker).ExecuteAsync(request, token);
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Idle.Replace("IDLE", "RUNNING", StringComparison.Ordinal), token);

        var result = await operation;
        Assert.Equal("notSent", result.Outcome);
        Assert.Equal("driver", result.Source);
        Assert.Contains("驱动未发送", result.Message);
        Assert.Equal(1, broker.RequestCount);
    }

    [Theory]
    [InlineData("""{"print":{"msg":1,"gcode_state":"RUNNING","gcode_state":"IDLE"}}""", "transport")]
    [InlineData("""{"print":{"msg":1,"home_flag":1,"home_flag":7}}""", "transport")]
    [InlineData("""{"print":{"msg":"unexpected","gcode_state":"IDLE"}}""", "transport")]
    [InlineData("""{"print":{"command":"push_status","msg":0,"fun":"4000000000"}}""", "transport")]
    [InlineData("""{"print":{"msg":0}}""", "transport")]
    [InlineData("""{"print":{"command":"push_status","ipcam":{"ipcam_dev":"1"}}}""", "transport")]
    [InlineData("""{"print":{"msg":1,"gcode_state":"RUNNING"}}""", "driver")]
    [InlineData("""{"print":{"msg":1,"home_flag":3}}""", "driver")]
    public async Task Updates_between_the_full_report_and_dispatch_can_lock_a_jog(string update, string source)
    {
        var session = new BambuControlSession(DeviceId, AccessCode);
        using var client = new MqttClientFactory().CreateMqttClient();
        session.Receive(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(Idle)));
        Assert.True(session.Ready.IsCompletedSuccessfully);
        session.Receive(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(update)));
        var result = await session.SendAsync(client, Jog, CancellationToken.None);

        Assert.Equal("notSent", result.Outcome);
        Assert.Equal(source, result.Source);
    }

    [Theory]
    [InlineData("result")]
    [InlineData("errno")]
    [InlineData("err_code")]
    public void Commandless_replies_are_ineligible_for_preflight(string field)
    {
        var session = new BambuControlSession(DeviceId, AccessCode);
        string frame = $$$"""{"print":{"msg":0,"gcode_state":"IDLE","{{{field}}}":0}}""";
        session.Receive(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(frame)));
        Assert.False(session.Ready.IsCompleted);
    }

    [Theory]
    [InlineData(-2, true)]
    [InlineData(-2, false)]
    [InlineData(-16783, false)]
    public async Task Rejects_only_on_the_matching_reply_and_preserves_the_device_evidence(int error, bool reason)
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker).ExecuteAsync(new("set", "chamber", "targetCelsius", "40"), token);
        var id = await WaitForControlAsync(broker, operation, "print", "set_ctt", token);
        await broker.ReportAsync("""{"print":{"command":"set_ctt","sequence_id":"0","result":"success"}}""", token);
        await broker.ReportAsync($$$"""{"print":{"command":"set_fan","sequence_id":"{{{id}}}","result":"success"}}""", token);
        await broker.ReportAsync($$$"""{"print":{"command":"push_status","sequence_id":"{{{id}}}","hms":[{"code":9}]}}""", token);
        await broker.ReportAsync($$$"""{"print":{"command":"set_ctt","sequence_id":"{{{id}}}","result":"pending"}}""", token);
        string details = reason ? ""","reason":"未允许切换","message":"fake-1234" """ : string.Empty;
        await broker.ReportAsync($$$"""{"print":{"command":"set_ctt","sequence_id":"{{{id}}}","errno":{{{error}}}{{{details}}}}}""", token);

        var result = await operation;
        Assert.Equal("rejected", result.Outcome);
        Assert.Equal("printer", result.Source);
        Assert.Equal("set_ctt", result.Command);
        Assert.Contains(new ControlField("errno", error.ToString(System.Globalization.CultureInfo.InvariantCulture)), result.Fields!);
        if (reason)
        {
            Assert.Contains(new ControlField("reason", "未允许切换"), result.Fields!);
            Assert.DoesNotContain(result.Fields!, field => field.Value.Contains(AccessCode, StringComparison.Ordinal));
        }
        else
        {
            Assert.Single(result.Fields!);
        }

        Assert.Equal(2, broker.RequestCount);
    }

    [Theory]
    [InlineData("on", true)]
    [InlineData("off", false)]
    public async Task Accepted_setting_reads_a_new_report_in_the_same_session(string actual, bool matches)
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker).ExecuteAsync(Light, token);
        var id = await WaitForControlAsync(broker, operation, "system", "ledctrl", token);
        await broker.ReportAsync(Idle.Replace("off", "on", StringComparison.Ordinal), token);
        await broker.ReportAsync($$$"""{"system":{"command":"ledctrl","sequence_id":"{{{id}}}","result":"SUCCESS"}}""", token);
        var fresh = await broker.ThirdRequest.Task.WaitAsync(token);
        AssertPushAll(fresh);
        await broker.ReportAsync(Idle.Replace("off", actual, StringComparison.Ordinal), token);

        var result = await operation.WaitAsync(TimeSpan.FromSeconds(matches ? 1 : 3), token);
        Assert.Equal("accepted", result.Outcome);
        Assert.Equal("printer", result.Source);
        Assert.Equal("ledctrl", result.Command);
        Assert.NotNull(result.Readback);
        Assert.Equal(actual, result.Readback.Actual);
        Assert.Equal(matches, result.Readback.Matches);
        Assert.NotNull(result.Readback.ObservedAt);
        Assert.Contains(matches ? "已读回目标值" : "尚未读回目标值", result.Message);
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("match", "on", true)]
    [InlineData("expiry", "flashing", false)]
    public async Task A_stale_first_readback_uses_the_latest_delta_without_republishing(string scenario, string mode, bool matches)
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker).ExecuteAsync(Light, token);
        var id = await WaitForControlAsync(broker, operation, "system", "ledctrl", token);
        await broker.ReportAsync($$$"""{"system":{"command":"ledctrl","sequence_id":"{{{id}}}","result":"success"}}""", token);
        AssertPushAll(await broker.ThirdRequest.Task.WaitAsync(token));
        await broker.ReportAsync(Idle, token);
        await Task.Delay(TimeSpan.FromMilliseconds(150), token);
        await broker.ReportAsync($$$"""{"print":{"msg":1,"lights_report":[{"node":"chamber_light","mode":"{{{mode}}}"}]}}""", token);
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(scenario == "expiry" ? 3 : 1), token);

        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(mode, result.Readback?.Actual);
        Assert.Equal(matches, result.Readback?.Matches);
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("disconnect", false, "off")]
    [InlineData("disconnect", true, "flashing")]
    [InlineData("cancel", false, "off")]
    [InlineData("cancel", true, "flashing")]
    public async Task Interrupted_readback_keeps_the_last_processed_report_without_republishing(
        string interruption, bool sendDelta, string expected)
    {
        const string delta = """{"print":{"msg":1,"lights_report":[{"node":"chamber_light","mode":"flashing"}]}}""";
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var client = new MqttClientFactory().CreateMqttClient();
        var session = new BambuControlSession(DeviceId, AccessCode);
        session.Listen(client);
        var options = BambuLanReader.CreateOptions("127.0.0.1", DeviceId, AccessCode, broker.Port, [broker.Root]);
        await BambuLanReader.RequestReportAsync(client, options, DeviceId, token);
        var operation = SendWhenReadyAsync();
        var id = await WaitForControlAsync(broker, operation, "system", "ledctrl", token);
        await broker.ReportAsync($$$"""{"system":{"command":"ledctrl","sequence_id":"{{{id}}}","result":"success"}}""", token);
        AssertPushAll(await broker.ThirdRequest.Task.WaitAsync(token));

        // MQTTnet invokes this handler after the session's synchronous report handler.
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += args =>
        {
            if (args.ApplicationMessage.ConvertPayloadToString() == (sendDelta ? delta : Idle))
                processed.TrySetResult();
            return Task.CompletedTask;
        };
        await broker.ReportAsync(Idle, token);
        if (sendDelta)
            await broker.ReportAsync(delta, token);
        await processed.Task.WaitAsync(token);
        Assert.False(operation.IsCompleted);
        if (interruption == "disconnect")
            await broker.StopAsync();
        else
            await caller.CancelAsync();

        var result = await operation.WaitAsync(TimeSpan.FromSeconds(1), token);
        Assert.Equal("accepted", result.Outcome);
        Assert.Equal(expected, result.Readback?.Actual);
        Assert.False(result.Readback?.Matches);
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(3, broker.RequestCount);

        async Task<PrinterControlResult> SendWhenReadyAsync()
        {
            await session.Ready.WaitAsync(token);
            return await session.SendAsync(client, Light, caller.Token);
        }
    }

    [Fact]
    public async Task A_fan_can_pass_through_intermediate_speeds_before_reaching_its_setting()
    {
        const string baseline = """
            {"print":{"command":"push_status","msg":0,"gcode_state":"FINISH","device":{"airduct":{
            "modeCur":0,"modeList":[{"modeId":0,"ctrl":[32]}],"parts":[{"id":32,"state":0}]}}}}
            """;
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker).ExecuteAsync(new("set", "fans/left", "speedPercent", "30"), token);
        var id = await WaitForControlAsync(broker, operation, "print", "set_fan", token, baseline);
        await broker.ReportAsync($$$"""
            {"print":{"command":"set_fan","sequence_id":"{{{id}}}","is_from_mqtt":true,
            "fan_index":2,"speed":30,"errno":0,"reason":""}}
            """, token);
        AssertPushAll(await broker.ThirdRequest.Task.WaitAsync(token));
        await broker.ReportAsync(baseline, token);
        await broker.ReportAsync("""{"print":{"msg":1,"device":{"airduct":{"parts":[{"id":32,"state":40}]}}}}""", token);
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        await broker.ReportAsync("""{"print":{"msg":1,"device":{"airduct":{"parts":[{"id":32,"state":30}]}}}}""", token);
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(2), token);
        Assert.Equal("accepted", result.Outcome);
        Assert.Equal("30", result.Readback?.Actual);
        Assert.True(result.Readback?.Matches);
        Assert.Equal(3, broker.RequestCount);
    }

    [Fact]
    public async Task Losing_readback_keeps_the_receipt_but_discards_the_old_value()
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker).ExecuteAsync(Light, token);
        var id = await WaitForControlAsync(broker, operation, "system", "ledctrl", token);
        await broker.ReportAsync($$$"""{"system":{"command":"ledctrl","sequence_id":"{{{id}}}","result":"success"}}""", token);
        AssertPushAll(await broker.ThirdRequest.Task.WaitAsync(token));
        await broker.StopAsync();

        var result = await operation;
        Assert.Equal("accepted", result.Outcome);
        Assert.Contains("尚未读回目标值", result.Message);
        Assert.Null(result.Readback);
    }

    [Fact]
    public async Task Accepted_jog_does_not_infer_motion_from_a_receipt_or_homing_state()
    {
        await using var broker = await BrokerPrinter.StartAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker).ExecuteAsync(Jog, token);
        var id = await WaitForControlAsync(broker, operation, "print", "xyz_ctrl", token);
        await broker.ReportAsync($$$"""{"print":{"command":"xyz_ctrl","sequence_id":"{{{id}}}","result":"success"}}""", token);
        AssertPushAll(await broker.ThirdRequest.Task.WaitAsync(token));
        await broker.ReportAsync(Idle, token);
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(1), token);

        Assert.Equal("accepted", result.Outcome);
        Assert.Contains("机旁确认", result.Message);
        Assert.Null(result.Readback?.Matches);
        Assert.Null(result.Readback?.Actual);
        Assert.Equal(3, broker.RequestCount);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("incomplete")]
    [InlineData("silence")]
    public async Task Jog_is_never_retried_on_timeout_or_disconnect(string scenario)
    {
        await using var broker = await BrokerPrinter.StartInterruptibleAsync(DeviceId, AccessCode);
        using var deadline = new CancellationTokenSource(Limit);
        var token = deadline.Token;
        var operation = Driver(broker, TimeSpan.FromSeconds(4)).ExecuteAsync(Jog, token);
        var id = await WaitForControlAsync(broker, operation, "print", "xyz_ctrl", token);
        if (scenario == "disconnect")
            await broker.StopAsync();
        else if (scenario == "incomplete")
            await broker.ReportAsync($$$"""{"print":{"command":"xyz_ctrl","sequence_id":"{{{id}}}","errno":0}}""", token);

        var result = await operation;
        Assert.Equal("unknown", result.Outcome);
        Assert.Equal("xyz_ctrl", result.Command);
        Assert.Contains("执行结果未知", result.Message);
        if (scenario == "incomplete")
            Assert.Equal(new ControlField("errno", "0"), Assert.Single(result.Fields!));
        else
            Assert.Equal("transport", result.Source);
        Assert.Equal(1, broker.ConnectCount);
        Assert.Equal(2, broker.RequestCount);
    }

    private static BambuControlDriver Driver(BrokerPrinter broker, TimeSpan? timeout = null) =>
        new(new Current(), broker.Port, [broker.Root], timeout);

    private static async Task<string> WaitForControlAsync(BrokerPrinter broker, Task<PrinterControlResult> operation,
        string group, string command, CancellationToken token, string baseline = Idle)
    {
        AssertPushAll(await broker.Request.Task.WaitAsync(token));
        Assert.Equal($"device/{DeviceId}/report", await broker.Subscription.Task.WaitAsync(token));
        await broker.ReportAsync(baseline, token);
        if (await Task.WhenAny(broker.SecondRequest.Task, operation).WaitAsync(token) == operation)
            Assert.Fail((await operation).Message);
        var request = await broker.SecondRequest.Task.WaitAsync(token);
        Assert.False(request.Retain);
        Assert.Equal($"device/{DeviceId}/request", request.Topic);
        using var payload = JsonDocument.Parse(request.Payload);
        var envelope = payload.RootElement.GetProperty(group);
        Assert.Equal(command, envelope.GetProperty("command").GetString());
        var id = envelope.GetProperty("sequence_id").GetString();
        Assert.NotNull(id);
        Assert.NotEqual("0", id, StringComparer.Ordinal);
        return id;
    }

    private static void AssertPushAll(MqttApplicationMessage request)
    {
        using var payload = JsonDocument.Parse(request.Payload);
        Assert.Equal("pushall", payload.RootElement.GetProperty("pushing").GetProperty("command").GetString());
    }

    private sealed class Current : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => new("bench", new("127.0.0.1", DeviceId));

        public string ReadCredential(string expectedDriverKey) => AccessCode;
    }
}
