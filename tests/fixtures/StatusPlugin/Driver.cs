using System.Diagnostics.CodeAnalysis;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<ICurrentPrinter>();
        services.ImportService<IPrinterCommandHost>();
        services.AddScoped<StatusDriver>();
        services.AddScoped<JobDriver>();
        services.ExportScoped<IPrinterStorageDriver>(sp => sp.GetRequiredService<JobDriver>(), key: "fixture/lan");
        services.ExportScoped<IPrinterDriver>(sp => sp.GetRequiredService<StatusDriver>(), key: "fixture/lan");
        services.ExportScoped<IPrinterCameraDriver>(sp => sp.GetRequiredService<StatusDriver>(), key: "fixture/lan");
#if !LEGACY_CAMERA_ONLY
        services.ExportScoped<IPrinterJobDriver>(sp => sp.GetRequiredService<JobDriver>(), key: "fixture/lan");
        services.ExportScoped<IPrinterCameraStreamDriver>(sp => sp.GetRequiredService<StatusDriver>(), key: "fixture/lan");
        services.ExportScoped<IPrinterControlDriver>(sp => sp.GetRequiredService<StatusDriver>(), key: "fixture/lan");
#endif
        services.ExportScoped<IPrinterWatchDriver>(sp => sp.GetRequiredService<StatusDriver>(), key: "fixture/lan");
    }
}

internal sealed class StatusDriver(ICurrentPrinter current) :
    IPrinterDriver, IPrinterCameraDriver, IPrinterCameraStreamDriver, IPrinterWatchDriver, IPrinterControlDriver, IDisposable
{
    private const string CurrentCamera = "cameras/4";
    private const string OtherCamera = "cameras/5";
    private bool failCleanup;
    private int progress;
    private string? liveCamera;
    private int frames;

    [SuppressMessage("Design", "S3877", Justification = "The smoke test verifies that the host isolates a third-party driver's disposal failure.")]
    public void Dispose()
    {
        if (failCleanup)
            throw new IOException("fixture-cleanup-diagnostic");
    }

    public CredentialInput? CredentialInput => new("FABER_FIXTURE_KEY", "测试凭据", "测试凭据不能为空。", null);
    public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);

    public Task<PrinterControlResult> ExecuteAsync(PrinterControlRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = current.GetTarget("fixture/lan");
        return Task.FromResult((target.Connection.Host, request) switch
        {
            ("first.local", ("set", "printer", "level", "2", null)) =>
                new PrinterControlResult("accepted", "printer", "设备已接受。", "set_level",
                    Readback: new("2", true, DateTimeOffset.UtcNow.ToString("O"))),
            ("second.local", ("invoke", "printer", "pulse", "1", "count")) =>
                new("rejected", "printer", "打印机拒绝。", "pulse",
                    [new("errno", "-42"), new("reason", current.ReadCredential("fixture/lan")!)]),
            _ => new("notSent", "driver", "驱动未发送。测试设备或参数不匹配。"),
        });
    }

    public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = current.GetTarget("fixture/lan");
        failCleanup = target.Connection.Host is "cleanup.local" or "read-and-cleanup.local";
        if (target.Connection.Host == "read-and-cleanup.local")
            throw new IOException("模拟读取失败。");
        if (target.Connection.Host == "timeout.local")
            throw new OperationCanceledException("模拟驱动内部超时。");
        if (target.Connection.Host == "leak.local")
            throw new IOException($"示例错误，认证字段 {current.ReadCredential("fixture/lan")}");
        if (target.Connection.Host == "malformed.local")
            return Task.FromResult(new PrinterObservation(DateTimeOffset.UnixEpoch.ToString("O"),
                [new("status", "complete")], [null!], []));
        return Task.FromResult(Inspect(target, request));
    }

    private static PrinterObservation Inspect(PrinterTarget target, PrinterReadRequest request)
    {
        var snapshot = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O"));
        var camera = Camera(target);
        string coverage = target.Connection.Host == "unknown.local" ? "partial" : "complete";
        if (request.Sections.Length == 0)
        {
            List<string> sections = ["status", "fixture.channel"];
            if (camera is not null) sections.Add("cameras");
            sections.Add("storage");
#if !LEGACY_CAMERA_ONLY
            sections.Add("print-options");
#endif
            snapshot.SetAvailableSections(sections.ToArray(), coverage);
        }

        foreach (var section in request.Sections)
        {
            if (section == "status")
            {
                snapshot.Root.Add(FaberComponents.PrintStatus, new PrintStatus("IDLE", target.Connection.Host,
                    null, null, null, null, null, null));
            }
            else if (section == "cameras")
            {
                if (camera is not null)
                {
                    snapshot.Root.AddChild(CurrentCamera, FaberComponents.Camera, camera);
                    snapshot.Root.AddChild(OtherCamera, FaberComponents.Camera, camera with { Current = false });
                }
                snapshot.SetCoverage(section, coverage);
                continue;
            }
            else if (section == "fixture.channel")
            {
                snapshot.Root.Add("fixture.vendor", 17, new Temperature(33.5), ComponentJson.Default.Temperature);
#if !LEGACY_CAMERA_ONLY
                snapshot.Root.Add(FaberComponents.Controls, new PrinterControls(
                    [new("level", "integer", true, Minimum: 0, Maximum: 3, Step: 1)],
                    [new("pulse", "integer", true, Values: ["1"], Argument: "count")]));
#endif
            }
            else
            {
                snapshot.SetCoverage(section, "unsupported");
                continue;
            }
            snapshot.SetCoverage(section, "complete");
        }
        return snapshot.Build();
    }

    Task<CameraSnapshot> IPrinterCameraDriver.SnapshotAsync(string? cameraId, CancellationToken token)
    {
        string selected = SelectCamera(cameraId, false, token);
        return Task.FromResult(new CameraSnapshot(selected, DateTimeOffset.UtcNow.ToString("O"), "/9j/4AAB/9k="));
    }

    public Task LiveAsync(string? cameraId, CancellationToken token)
    {
        SelectCamera(cameraId, true, token);
        return Task.CompletedTask;
    }

    public Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token) =>
        Frame(SelectCamera(cameraId, false, token), key: true);

    private Task<CameraStreamFrame> Frame(string selected, bool key)
    {
        // Structural Annex B samples. The lens and frame numbers make routing and ordering observable.
        byte lens = selected == CurrentCamera ? (byte)4 : (byte)5;
        byte[] bytes = key
            ? [0, 0, 0, 1, 0x67, 0x64, 0xff, 0, 0, 1, 0x68, 0xce, 0, 0, 1, 0x65, 0x88, 0, 0xff, lens]
            : [0, 0, 1, 0x41, 0x80, (byte)frames, 0xfe];
        if (key && current.GetTarget("fixture/lan").Connection.Host == "large.local")
        {
            int prefix = bytes.Length;
            Array.Resize(ref bytes, 8 * 1024 * 1024);
            bytes.AsSpan(prefix).Fill(0xff);
        }
        return Task.FromResult(new CameraStreamFrame(selected, DateTimeOffset.UtcNow.ToString("O"),
            "h264-annex-b", key, Convert.ToBase64String(bytes)));
    }

    private static PrinterCamera? Camera(PrinterTarget target) => target.Connection.Host switch
    {
        "no-camera.local" or "unknown.local" => null,
        "closed.local" => new(null, null, true, false, false, false, "局域网实况已关闭，请在打印机上开启后重试。"),
        "photo.local" => new(null, null, true, true, true, false, "不支持实况。"),
        "video.local" => new(null, null, true, true, false, true, "不支持截图。"),
        _ => new(null, null, true, true, true, true, null),
    };

    private string SelectCamera(string? cameraId, bool live, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = current.GetTarget("fixture/lan");
        failCleanup = live && target.Connection.Host == "cleanup.local";
        var camera = Camera(target) ?? throw new IOException(target.Connection.Host == "unknown.local"
            ? $"暂时无法确认打印机 {target.Name} 的相机能力，请稍后重试。"
            : $"打印机 {target.Name} 不支持相机功能。");
        cameraId ??= CurrentCamera;
        if (cameraId is not (CurrentCamera or OtherCamera))
            throw new IOException("未找到镜头。");
        if (!(live ? camera.Live : camera.Snapshot))
            throw new IOException(camera.Available == false
                ? $"打印机 {target.Name} 的{camera.Reason}"
                : $"镜头 {cameraId} {camera.Reason}");
        return cameraId;
    }

    public Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token)
    {
        string selected = SelectCamera(cameraId, true, token);
        if (liveCamera is not null && cameraId != liveCamera)
            throw new IOException("实况镜头未固定。");
        liveCamera = selected;
        return Frame(selected, key: frames++ == 0);
    }

    public Task<PrinterObservation> NextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = current.GetTarget("fixture/lan");
        if (progress == 2)
            throw new IOException("模拟监看连接断开。");

        var snapshot = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O"));
        snapshot.SetCoverage("status", "complete");
        snapshot.SetCoverage("temperatures", "unsupported");
        snapshot.SetCoverage("errors", "unsupported");
        snapshot.Root.Add(FaberComponents.PrintStatus, new PrintStatus("RUNNING", target.Connection.Host,
            ++progress, null, null, null, null, null));
        return Task.FromResult(snapshot.Build());
    }
}
