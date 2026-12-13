using System.Diagnostics.CodeAnalysis;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Drivers.Bambu;

// One subscription guards one operation. Losing the selected source is terminal,
// even if a later report switches back while the previous stream is still open.
internal sealed class BambuCameraSession(string deviceId, string printerName, bool live)
{
    private readonly BambuReports reports = new(deviceId);
    private readonly Lock gate = new();
    private readonly TaskCompletionSource baseline = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? selected;
    private string? failure;
    private bool finished;

    [SuppressMessage("Usage", "MA0054", Justification = "Only expose the verified source failure, without transport details.")]
    internal async Task RunAsync(MqttClientOptions options, string? requested,
        Func<string, CancellationToken, Task> capture, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += message => OnReportAsync(message.ApplicationMessage, lifetime);
        client.DisconnectedAsync += args => args.ClientWasConnected
            ? FailAsync("打印机状态连接已断开，无法继续确认相机来源。", lifetime)
            : Task.CompletedTask;
        try
        {
            await DiscoverAsync(client, options, lifetime.Token);
            string id;
            lock (gate)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                id = reports.Cameras.Select(requested, live, printerName);
                selected = id;
            }

            await capture(id, lifetime.Token);
            lock (gate)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                reports.Cameras.Select(id, live, printerName);
                finished = true;
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException(failure);
        }
        finally
        {
            Finish();
        }
    }

    // Close observation and collect any earlier MQTT failure under the same lock as FailAsync.
    internal string? Finish()
    {
        lock (gate)
        {
            finished = true;
            return failure;
        }
    }

    internal void Deliver(TaskCompletionSource<CameraStreamFrame> response, CameraStreamFrame frame, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            reports.Cameras.Select(frame.CameraId, live, printerName);
            response.SetResult(frame);
        }
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Translate the internal discovery deadline, not caller cancellation.")]
    private async Task DiscoverAsync(IMqttClient client, MqttClientOptions options, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        bool requested = false;
        try
        {
            await BambuLanReader.RequestReportAsync(client, options, deviceId, deadline.Token);
            requested = true;
            await baseline.Task.WaitAsync(deadline.Token);
        }
        catch (Exception) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // A valid delta still allows selection if its source and protocol are unambiguous.
            lock (gate)
            {
                if (!requested || reports.Latest is null)
                    throw new TimeoutException("等待打印机相机报告超时。请检查设备和局域网连接。");
            }
        }
    }

    private Task OnReportAsync(MqttApplicationMessage message, CancellationTokenSource lifetime)
    {
        if (!BambuLanReader.IsReport(message, deviceId))
            return Task.CompletedTask;

        lock (gate)
        {
            if (finished || !reports.Merge(message.Payload, DateTimeOffset.UtcNow))
                return Task.CompletedTask;
            if (reports.HasFullReport)
                baseline.TrySetResult();
            if (selected is not null)
            {
                try
                {
                    reports.Cameras.Select(selected, live, printerName);
                }
                catch (IOException)
                {
                    return FailAsync("当前镜头或实况状态已变化。请重新查询相机后重试。", lifetime);
                }
            }
            return Task.CompletedTask;
        }
    }

    private Task FailAsync(string message, CancellationTokenSource lifetime)
    {
        lock (gate)
        {
            if (finished || failure is not null)
                return Task.CompletedTask;
            failure = message;
            return lifetime.CancelAsync();
        }
    }
}
