using System.Text.Json;
using Faber.Sdk;

namespace Faber.Serve;

internal sealed record ProbeResult(ProgressReading? Progress, ProbeFailure? Failure, JobObservation? Job = null, ProbeAlerts? Alerts = null,
    Dictionary<string, JsonElement>? Parts = null)
{
    internal static ProbeResult Failed(ProbeFailure failure) => new(null, failure);
}

internal sealed record ConnectionReading(string State, QueryError? Error)
{
    internal static readonly ConnectionReading Unknown = new("unknown", null);

    internal static ConnectionReading Failed(ProbeFailure failure) => new("error", failure switch
    {
        ProbeFailure.MissingCredential => new("missingCredential", "打印机凭据缺失，请重新保存。"),
        ProbeFailure.MissingConfiguration or ProbeFailure.Configuration => new("invalidConfiguration", "请核对打印机连接参数。"),
        ProbeFailure.Authentication => new("authenticationFailed", "打印机拒绝登录，请核对访问码或 API Key。"),
        ProbeFailure.Permission => new("permissionDenied", "打印机拒绝访问，请检查读取权限。"),
        ProbeFailure.Certificate => new("certificateError", "请核对设备标识、证书和系统时间。"),
        ProbeFailure.Protocol => new("protocolError", "打印机持续返回无效状态，请检查协议兼容性。"),
        ProbeFailure.DriverUnavailable => new("driverUnavailable", "未安装匹配的打印机驱动。"),
        _ => new("unknown", "无法确认打印机状态。")
    });
}

// All times are monotonic elapsed durations. The offline deadline is independent
// of retry scheduling and can expire during a slow read or a long backoff.
internal sealed class ConnectionMonitor(bool previouslyOnline = false)
{
    private static readonly int[] RetrySeconds = [0, 1, 2, 4, 8, 15, 30];
    private static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(30);
    private TimeSpan? lostSince;
    private int retry;
    private bool invalidReport;
    private bool wasOnline = previouslyOnline;

    internal TimeSpan Next { get; private set; }
    internal ConnectionReading Current { get; private set; } = ConnectionReading.Unknown;

    internal void Tick(TimeSpan now)
    {
        if (Current.State == "reconnecting" && now - lostSince >= OfflineAfter)
            Current = new("offline", null);
    }

    internal bool Record(ProbeFailure? failure, TimeSpan started, TimeSpan now)
    {
        bool repeatedProtocolError = invalidReport && failure == ProbeFailure.Protocol;
        invalidReport = failure == ProbeFailure.Protocol;
        if (failure == ProbeFailure.Transport || (invalidReport && !repeatedProtocolError))
        {
            lostSince ??= started;
            Current = new(now - lostSince >= OfflineAfter ? "offline" : "reconnecting", null);
            int delay = RetrySeconds[retry];
            retry = Math.Min(retry + 1, RetrySeconds.Length - 1);
            Next = now + TimeSpan.FromSeconds(delay);
            return delay == 0;
        }

        lostSince = null;
        retry = 0;
        if (failure is null)
        {
            wasOnline = true;
            Current = new("online", null);
            Next = started + TimeSpan.FromSeconds(2);
        }
        else
        {
            Current = !wasOnline && failure is ProbeFailure.MissingConfiguration or ProbeFailure.MissingCredential
                ? new("unconfigured", null) : ConnectionReading.Failed(failure.Value);
            Next = now + TimeSpan.FromSeconds(30);
        }
        return false;
    }
}
