using System.Globalization;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuCameraState
{
    private readonly SortedSet<int> supported = [];
    private bool hasBaseline;
    private bool hasList;
    private bool invalidList;
    private int? current;
    private bool invalidCurrent;
    private bool? ready;
    private Protocol? urlProtocol;
    private Protocol? localProtocol;

    internal bool HasEvidence => ready == true || supported.Count > 0 || current.HasValue || HasStreamEvidence;

    internal string Coverage => hasBaseline && hasList && current.HasValue && IdentityKnown ? "complete" : "partial";

    private bool HasStreamEvidence => StreamProtocol != Protocol.Unknown;

    private Protocol StreamProtocol => localProtocol == Protocol.Disabled
        ? Protocol.Disabled
        : urlProtocol ?? localProtocol ?? Protocol.Unknown;

    private bool IdentityKnown => !invalidCurrent && !invalidList
        && (current is int id ? !hasList || supported.Contains(id) : supported.Count == 0 && HasStreamEvidence);

    internal void Merge(JsonElement print, bool full)
    {
        bool present = print.TryGetProperty("ipcam", out var camera);
        if (full || (present && camera.ValueKind != JsonValueKind.Object))
        {
            supported.Clear();
            hasList = false;
            invalidList = false;
            current = null;
            invalidCurrent = false;
            ready = null;
            urlProtocol = null;
            localProtocol = null;
        }

        hasBaseline |= full;
        if (camera.ValueKind != JsonValueKind.Object)
            return;

        if (camera.TryGetProperty("support_liveview_cams", out var list))
            ReplaceList(list);
        if (camera.TryGetProperty("current_liveview", out var source))
        {
            int id = ReadNumber(source);
            current = id >= 0 ? id : null;
            invalidCurrent = id < -1;
        }

        if (camera.TryGetProperty("ipcam_dev", out var device))
            ready = device.ValueKind == JsonValueKind.String && device.ValueEquals("1");
        if (camera.TryGetProperty("rtsp_url", out var url))
            urlProtocol = ReadUrl(url);
        if (camera.TryGetProperty("liveview", out var liveview))
            MergeLiveview(liveview);
    }

    internal void AddEntities(SnapshotBuilder builder)
    {
        foreach (var (id, camera) in Lenses())
            builder.Root.AddChild(id, FaberComponents.Camera, camera);
    }

    internal string Select(string? cameraId, bool live, string printerName)
    {
        foreach (var (id, camera) in Lenses())
        {
            if (cameraId is null ? camera.Current == true : cameraId == id)
                return RequireOperation(id, camera, live, printerName);
        }

        if (cameraId is null && supported.Count > 1)
            throw new IOException($"无法确认打印机 {printerName} 的当前镜头，请在设备上选中镜头并用 --camera 指定镜头 ID。");
        if (cameraId is not null && Coverage == "complete")
        {
            string requested = IsCameraId(cameraId) ? " " + cameraId : string.Empty;
            throw new IOException($"未找到镜头{requested}，请运行 printer inspect --printerName {printerName} --section cameras 核对镜头 ID。");
        }

        throw new IOException($"暂时无法确认打印机 {printerName} 的相机能力，请稍后重试。");
    }

    internal static string RequireOperation(string id, PrinterCamera camera, bool live, string printerName)
    {
        if (live ? camera.Live : camera.Snapshot)
            return id;
        if (camera.Reason is { } reason)
            throw new IOException($"打印机 {printerName}，{reason}");

        throw new IOException($"镜头 {id} 不支持{(live ? "实况" : "截图")}。");
    }

    private IEnumerable<(string Id, PrinterCamera Camera)> Lenses()
    {
        foreach (int id in supported)
            yield return (EntityId(id), Describe(id));
        if (current is int source && !supported.Contains(source))
            yield return (EntityId(source), Describe(source));
        if (supported.Count == 0 && current is null && HasStreamEvidence)
            yield return ("cameras/default", Describe(null));
    }

    private PrinterCamera Describe(int? id)
    {
        if (!IdentityKnown)
            return new(null, null, null, null, false, false, "无法确认当前实况镜头，请在打印机上核对镜头。");
        if (id != current)
            return new(null, null, false, false, false, false, "请先在打印机上选中此镜头。");

        return StreamProtocol switch
        {
            Protocol.Disabled => new(null, null, true, false, false, false, "局域网实况已关闭，请在打印机上开启后重试。"),
            _ when ready == false => new(null, null, true, false, false, false, "相机尚未就绪，请稍后重试。"),
            Protocol.Rtsps => new(null, null, true, true, true, true, null),
            Protocol.Unsupported => new(null, null, true, false, false, false, "当前驱动不支持此局域网实况协议。"),
            _ => new(null, null, true, null, false, false, "暂时无法确认局域网实况协议，请稍后重试。"),
        };
    }

    private static bool IsCameraId(string id) => id == "cameras/default"
        || (id.StartsWith("cameras/", StringComparison.Ordinal)
            && int.TryParse(id.AsSpan("cameras/".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            && id == EntityId(number));

    private static string EntityId(int id) => "cameras/" + id.ToString(CultureInfo.InvariantCulture);

    private void ReplaceList(JsonElement list)
    {
        hasList = true;
        supported.Clear();
        invalidList = list.ValueKind != JsonValueKind.Array;
        if (invalidList)
            return;

        foreach (var item in list.EnumerateArray())
        {
            int id = ReadNumber(item);
            if (id >= 0)
                supported.Add(id);
            else
                invalidList = true;
        }
    }

    // -1 specifically means that no current number is known.
    private static int ReadNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int id) ? id : -2;

    private void MergeLiveview(JsonElement liveview)
    {
        if (liveview.ValueKind != JsonValueKind.Object)
            localProtocol = Protocol.Unknown;
        else if (liveview.TryGetProperty("local", out var local))
            localProtocol = local.ValueKind != JsonValueKind.String ? Protocol.Unknown : local.GetString() switch
            {
                "rtsps" => Protocol.Rtsps,
                "disabled" or "disable" => Protocol.Disabled,
                "local" or "rtsp" => Protocol.Unsupported,
                _ => Protocol.Unknown,
            };
    }

    private static Protocol ReadUrl(JsonElement url)
    {
        if (url.ValueKind != JsonValueKind.String)
            return Protocol.Unknown;
        string? value = url.GetString();
        if (value is "disable" or "disabled")
            return Protocol.Disabled;

        // Only retain the protocol. The endpoint and credentials come from registration.
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || address.Host.Length == 0 || !address.IsWellFormedOriginalString())
            return Protocol.Unknown;
        return address.Scheme == "rtsps" ? Protocol.Rtsps : Protocol.Unsupported;
    }

    private enum Protocol
    {
        Unknown,
        Disabled,
        Unsupported,
        Rtsps,
    }
}
