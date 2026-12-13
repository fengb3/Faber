using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Drivers.Bambu;

internal sealed class BambuControlSession(string deviceId, string accessCode)
{
    private readonly Lock gate = new();
    private readonly TaskCompletionSource baseline = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource readback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource readbackFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Studio uses signed decimal IDs and reserves 20000..29999 for its own commands.
    private readonly string sequenceId = RandomNumberGenerator.GetInt32(30000, int.MaxValue).ToString(CultureInfo.InvariantCulture);
    private BambuReports reports = new(deviceId);
    private BambuControlCommand? command;
    private PrinterControlResult? response;
    private PrinterControlRequest? pending;
    private ControlReadback? reading;
    private bool ended;

    internal Task Ready => baseline.Task;

    internal void Listen(IMqttClient client)
    {
        client.ApplicationMessageReceivedAsync += args =>
        {
            if (BambuLanReader.IsReport(args.ApplicationMessage, deviceId))
                Receive(args.ApplicationMessage.Payload);
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += _ =>
        {
            End();
            return Task.CompletedTask;
        };
    }

    private void End()
    {
        lock (gate)
        {
            ended = true;
            baseline.TrySetResult();
            receipt.TrySetResult();
            readback.TrySetResult();
            readbackFinished.TrySetResult();
        }
    }

    internal void Receive(ReadOnlySequence<byte> payload)
    {
        lock (gate)
        {
            if (ended)
                return;
            try
            {
                if (command is null)
                {
                    if (Merge(payload))
                        baseline.TrySetResult();
                }
                else if (response?.Outcome == "accepted")
                    ReceiveReadback(payload, pending!);
                else if (!receipt.Task.IsCompleted)
                    ReceiveReceipt(payload);
            }
            catch (Exception)
            {
                // Never use an older preflight after an unreadable state transition.
                End();
            }
        }
    }

    private bool Merge(ReadOnlySequence<byte> payload) =>
        reports.Merge(payload, DateTimeOffset.UtcNow, allowCameraOnly: false, strict: true) && reports.HasFullReport;

    private void ReceiveReadback(ReadOnlySequence<byte> payload, PrinterControlRequest request)
    {
        if (readbackFinished.Task.IsCompleted || !Merge(payload))
            return;

        var update = BambuControls.Readback(reports, request);
        if (reading is null || update.Actual is not null)
            reading = update;
        if (request.Operation != "set" || update.Matches == true)
            readbackFinished.TrySetResult();
        readback.TrySetResult();
    }

    private void ReceiveReceipt(ReadOnlySequence<byte> payload)
    {
        if (BambuControlReceipt.Parse(payload, command!, sequenceId, accessCode) is not { } result)
            return;

        response = result;
        if (result.Outcome == "unknown")
            return;

        // A status delta preceding the receipt or an echo in the receipt is not a readback.
        reports = new BambuReports(deviceId);
        receipt.TrySetResult();
    }

    internal async Task<PrinterControlResult> SendAsync(IMqttClient client, PrinterControlRequest request, CancellationToken token)
    {
        try
        {
            Task publish;
            lock (gate)
            {
                if (ended || !reports.HasFullReport)
                    return new("notSent", "transport", "驱动未发送。预检时连接中断或报告不完整。");
                if (BambuControls.Validate(reports, request) is { } error)
                    return new("notSent", "driver", $"驱动未发送。{error}");

                // Keep merging live changes up to dispatch. Once PublishAsync starts,
                // even a local write failure cannot prove the printer received nothing.
                var encoded = BambuControlCommands.Create(request, sequenceId, reports);
                var message = new MqttApplicationMessageBuilder().WithTopic($"device/{deviceId}/request")
                    .WithPayload(encoded.Payload).Build();
                token.ThrowIfCancellationRequested();
                command = encoded;
                pending = request;
                publish = client.PublishAsync(message, token);
            }

            await publish;
            await receipt.Task.WaitAsync(token);
            if (response?.Outcome == "accepted")
            {
                await BambuLanReader.RequestFullReportAsync(client, deviceId, token);
                await readback.Task.WaitAsync(token);
                // X2D can report the old setting first. Fans also report intermediate
                // speeds for several seconds. Wait for updates without sending again.
                var settleTime = TimeSpan.FromSeconds(command.Command == "set_fan" ? 10 : 2);
                await readbackFinished.Task.WaitAsync(settleTime, token);
            }
        }
        catch (Exception)
        {
            // Resolve from the evidence retained so far. Never republish a control request.
        }

        lock (gate)
        {
            if (command is null)
                return new("notSent", "driver", "驱动未发送。预检超时或无法生成控制命令。");
            if (response is null)
                return new("unknown", "transport", "执行结果未知。控制请求发送后未取得匹配的设备回执。", command.Command);
            return response.Outcome == "accepted" ? WithReadback(response, request, reading) : response;
        }
    }

    private static PrinterControlResult WithReadback(PrinterControlResult accepted, PrinterControlRequest request, ControlReadback? reading)
    {
        string message = reading?.Matches == true ? "设备已接受，已读回目标值。" : "设备已接受，尚未读回目标值。";
        if (request.Operation == "invoke")
            message = "设备已接受。点动方向与距离需机旁确认。";
        return accepted with { Message = message, Readback = reading };
    }
}
