using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Drivers.Bambu;

// Keep the live baseline and the dispatch decision under the same lock.
internal sealed class BambuJobSession : IDisposable
{
    private readonly IMqttClient client;
    private readonly string deviceId;
    private readonly string code;
    private readonly BambuReports reports;
    private TaskCompletionSource? refresh;
    private readonly TaskCompletionSource<JobReadback> matched = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private JobReadback? observed;
    private int? baselinePlate;
    private bool conflictingEvidence;
    private bool sawFailure;
    private int? skippedId;
    private ProjectIdentity? skipProject;
    private readonly Lock gate = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<JobResult> receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> confirmedId = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string sequence = RandomNumberGenerator.GetInt32(30000, int.MaxValue).ToString(CultureInfo.InvariantCulture);
    private BambuControlCommand? pending;
    private string? baseline;
    private string? baselineName;
    private string? baselineFile;
    private string? title;
    private bool ended;

    private BambuJobSession(string id, string code)
    {
        deviceId = id;
        this.code = code;
        reports = new(id) { ForJobCommands = true };
        client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += message =>
        {
            if (BambuLanReader.IsReport(message.ApplicationMessage, id))
                Receive(message.ApplicationMessage.Payload);
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += _ => { lock (gate) End(); return Task.CompletedTask; };
    }

    internal static Task<BambuJobSession> OpenAsync(ICurrentPrinter current, CancellationToken token) =>
        OpenAsync(BambuLanDriver.Bind(current, token), 8883, BambuLanReader.TrustedRoots, token);

    internal static async Task<BambuJobSession> OpenAsync((string Host, string DeviceId, string AccessCode) target,
        int port, X509Certificate2Collection roots, CancellationToken token)
    {
        var session = new BambuJobSession(target.DeviceId, target.AccessCode);
        try
        {
            var options = BambuLanReader.CreateOptions(target.Host, target.DeviceId, target.AccessCode, port, roots);
            await BambuLanReader.RequestReportAsync(session.client, options, target.DeviceId, token);
            await session.ready.Task.WaitAsync(token);
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    private void End()
    {
        ended = true;
        refresh?.TrySetResult();
        matched.TrySetCanceled();
        ready.TrySetResult();
        receipt.TrySetResult(new("unknown", "连接中断，执行结果未知。"));
        confirmedId.TrySetResult(string.Empty);
    }

    private void Receive(ReadOnlySequence<byte> payload)
    {
        lock (gate)
        {
            if (ended) return;
            try
            {
                if (pending is not null && BambuControlReceipt.Parse(payload, pending, sequence, code) is { } result)
                {
                    if (result.Outcome != "unknown") receipt.TrySetResult(new(result.Outcome, result.Message));
                    return;
                }
                Merge(payload);
            }
            catch (Exception) { End(); }
        }
    }

    private void Merge(ReadOnlySequence<byte> payload)
    {
        long before = reports.FullRevision;
        if (!reports.Merge(payload, DateTimeOffset.UtcNow, allowCameraOnly: false, strict: true)) return;
        if (reports.HasFullReport) ready.TrySetResult();
        if (before != reports.FullRevision) refresh?.TrySetResult();
        // Even before the first post-receipt pushall, an intervening switch
        // disqualifies later evidence. Returning to the original name is insufficient.
        if (pending is not null && title is null && reports.Latest is { } sample)
            TrackControlIdentity(sample);
        if (!receipt.Task.IsCompletedSuccessfully || receipt.Task.Result.Outcome != "accepted" || reports.Latest is not { } latest) return;
        if (title is not null)
        {
            var name = pending?.Command == "project_file" ? reports.JobTitle : latest.JobName;
            if (latest.DeviceTaskId is { } id && id != baseline && name == title
                && !reports.ConflictingPlatePath && BambuReports.JobActive(latest.State) == true)
                confirmedId.TrySetResult(id);
            return;
        }
        if (before == reports.FullRevision && observed is null) return;
        RecordControlReadback(latest);
    }

    private void TrackControlIdentity(PrinterSnapshot sample)
    {
        // Later reports can supply missing project fields but never a missing task ID.
        baselineName ??= reports.JobTitle;
        baselinePlate ??= reports.JobPlate;
        baselineFile ??= reports.JobFile;
        conflictingEvidence |= sample.DeviceTaskId != baseline
            || baselineName != reports.JobTitle
            || baselineFile != reports.JobFile
            || reports.ConflictingPlatePath
            || baselinePlate != reports.JobPlate
            || (skipProject is not null && !reports.IsCurrentProject(skipProject));
        if (pending?.Command != "stop") return;
        conflictingEvidence |= sample.State is "FINISH" or "IDLE" || (sawFailure && sample.State != "FAILED");
        sawFailure |= sample.State == "FAILED";
        conflictingEvidence |= sawFailure && reports.HasJobFault;
    }

    private void RecordControlReadback(PrinterSnapshot latest)
    {
        bool? matches = baseline is not null && !conflictingEvidence ? MatchesControl(latest.State) : null;
        observed = new(latest.State, latest.DeviceTaskId, reports.Skipped, reports.JobError, matches);
        if (matches == true || conflictingEvidence) matched.TrySetResult(observed);
        else if (pending?.Command == "stop" && matches == false && latest.State == "FAILED" && reports.JobError is null or 0)
            stopPending.TrySetResult();
    }

    private bool? MatchesControl(string? state) => pending?.Command switch
    {
        "pause" => state == "PAUSE",
        "resume" => state == "RUNNING",
        "stop" => state == "FAILED" && reports.JobError == 0x0300400c,
        "skip_objects" when skippedId is int id => reports.Skipped?.Contains(id),
        _ => null,
    };

    internal async Task RefreshAsync(CancellationToken token)
    {
        Task read;
        lock (gate)
        {
            if (ended) throw new IOException("读取工程期间连接中断。");
            refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
            read = refresh.Task;
        }
        await BambuLanReader.RequestFullReportAsync(client, deviceId, token);
        await read.WaitAsync(token);
    }

    internal T Read<T>(Func<BambuReports, T> read)
    {
        lock (gate)
        {
            if (ended || !reports.ReadyForJobs) throw new InvalidOperationException("未取得可用的 X2D 完整报告。");
            return read(reports);
        }
    }

    internal async Task<JobResult> SendAsync(Func<BambuReports, JsonObject> create, string? expectedTitle, CancellationToken token, bool uniqueTitle = false)
    {
        JobResult? result = null;
        try
        {
            Task publish;
            lock (gate)
            {
                if (ended || !reports.ReadyForJobs) return new("notSent", "连接已结束或状态未知，未发送。");
                var body = create(reports);
                body["sequence_id"] = sequence;
                string payload = new JsonObject { ["print"] = body }.ToJsonString();
                var command = new BambuControlCommand("print", (string)body["command"]!, null, payload);
                var message = new MqttApplicationMessageBuilder().WithTopic($"device/{deviceId}/request").WithPayload(payload).Build();
                token.ThrowIfCancellationRequested();
                skippedId = (int?)body["obj_list"]?[0];
                skipProject = skippedId.HasValue ? reports.Project() : null;
                title = expectedTitle;
                baseline = reports.Latest?.DeviceTaskId;
                baselineName = reports.JobTitle;
                baselineFile = reports.JobFile;
                conflictingEvidence = reports.ConflictingPlatePath;
                baselinePlate = reports.JobPlate;
                pending = command;
                publish = client.PublishAsync(message, token);
            }
            await publish;
            result = await receipt.Task.WaitAsync(token);
            if (result.Outcome != "accepted") return result;
            if (expectedTitle is null) return await ControlReadbackAsync(result, token);
            if (uniqueTitle) result = result with { Evidence = new(expectedTitle, baseline) };
            await BambuLanReader.RequestFullReportAsync(client, deviceId, token);
            string id = await confirmedId.Task.WaitAsync(TimeSpan.FromSeconds(6), token);
            return result with { DeviceTaskId = id.Length == 0 ? null : id };
        }
        catch (Exception ex)
        {
            if (result is not null) return result;
            if (receipt.Task.IsCompletedSuccessfully && pending is not null) return await receipt.Task;
            return Failure(ex);
        }
    }

    private async Task<JobResult> ControlReadbackAsync(JobResult result, CancellationToken token)
    {
        try
        {
            await BambuLanReader.RequestFullReportAsync(client, deviceId, token);
            var window = TimeSpan.FromSeconds(5);
            // A stop can have two stages: FAILED with zero, then the cancellation
            // code. Only the first provisional stop opens one more observation
            // window on the existing connection. Never republish the command.
            await Task.WhenAny(matched.Task, stopPending.Task).WaitAsync(window, token);
            var reading = await matched.Task.WaitAsync(window, token);
            return WithReadback(result, reading);
        }
        catch (Exception)
        {
            lock (gate) return WithReadback(result, observed);
        }
    }

    private JobResult WithReadback(JobResult result, JobReadback? reading)
    {
        if (pending?.Command != "stop") return result with { Readback = reading };
        var message = reading?.Matches == true
            ? "设备已受理终止请求，已读回同一任务的取消码。"
            : "设备已受理终止请求，尚未确认同一任务已取消。请核对任务编号和取消码，不要重发。";
        return result with { Readback = reading, Message = message };
    }

    private JobResult Failure(Exception ex)
    {
        if (pending is not null) return new("unknown", "请求发出后未取得匹配回执，请先核对打印机状态。");
        return new("notSent", ex is InvalidOperationException ? ex.Message : "发送前预检失败。");
    }

    public void Dispose() => client.Dispose();
}
