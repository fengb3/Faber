using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuStorage(ICurrentPrinter current, int port, X509Certificate2Collection roots, int mqttPort = 8883) : IPrinterStorageDriver
{
    public BambuStorage(ICurrentPrinter current) : this(current, 6000, BambuLanReader.TrustedRoots) { }

    internal async Task<BambuFileChannel> OpenAsync(CancellationToken token)
    {
        var target = BambuLanDriver.Bind(current, token);
        if (BambuModels.Resolve(null, target.DeviceId[..Math.Min(3, target.DeviceId.Length)])?.Id != "N6")
            throw new InvalidOperationException("文件服务仅适配已确认的 X2D。");
        return await BambuFileChannel.OpenAsync(target, port, mqttPort, roots, token);
    }

    public async Task<PrinterStorage> GetStorageAsync(CancellationToken cancellationToken)
    {
        using var deadline = Deadline(20, cancellationToken);
        try
        {
            await using var files = await OpenAsync(deadline.Token);
            return Describe(await files.AbilityAsync(deadline.Token));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("查询打印机文件服务的存储能力超时。", ex);
        }
    }

    internal static PrinterStorage Describe(JsonElement ability)
    {
        var writable = ability.GetProperty("upload_storage").EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
        var readable = ability.GetProperty("storage").EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
        bool internalRead = ability.TryGetProperty("allow_internal_model_download", out var value) && value.ValueKind == JsonValueKind.True;
        return new("usb", [
            new("usb", "机身 USB", writable.Contains("udisk") && readable.Contains("udisk"), [".gcode.3mf", ".gcode"], [".gcode.3mf", ".gcode"], "模型列表仅验证切片包可见。开打可能更新内置历史。"),
            new("internal", "内置历史区", internalRead && writable.Contains("emmc") && readable.Contains("emmc"), [".gcode.3mf"], [], "写入可能挤出旧记录。裸 G-code 及直接开打能力未知。"),
        ]);
    }

    internal static CancellationTokenSource Deadline(int seconds, CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        return deadline;
    }

    public async Task<StoredPrintFile> StoreAsync(StorageRequest request, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(1800, cancellationToken);
        var token = deadline.Token;
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            bool uploading = false;
            try
            {
                await using var files = await OpenAsync(token);
                return await StoreOnChannelAsync(files, request, token, () => uploading = true, conflicts);
            }
            catch (StoragePathOccupiedException collision) when (conflicts.Add(collision.Name))
            {
                // Init explicitly refused a new file. No data chunks were sent.
                // Close that session and verify the racing writer's path on a fresh channel.
            }
            catch (UploadRejectedException ex)
            {
                return new(string.Empty, false, "failed", ex.Message);
            }
            catch (Exception ex)
            {
                string detail = ex is IOException or InvalidOperationException ? ex.Message : "无法核实文件服务响应。";
                return new(string.Empty, false, uploading ? "unknown" : "notSent", detail);
            }
        }
    }

    internal static async Task<StoredPrintFile> StoreOnChannelAsync(BambuFileChannel files, StorageRequest request, CancellationToken token, Action? uploading = null, HashSet<string>? conflicts = null)
    {
        var storage = Describe(await files.AbilityAsync(token));
        CheckTarget(storage, request);
        using var input = File.OpenRead(request.Source);
        string expected = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
        string root = request.Storage == "usb" ? "/media/usb0/" : "/userdata/model/history/";
        int suffix = 0;
        while (true)
        {
            string name = Candidate(request.Name, suffix++);
            string path = root + name;
            var existing = await files.DownloadAsync(path, null, null, token);
            if (existing == expected) return new(path, true);
            if (existing is not null) continue;
            if (conflicts?.Contains(name) == true) throw new IOException("同一路径的存在性报告冲突，已停止发送。");
            input.Position = 0;
            uploading?.Invoke();
            await files.UploadAsync(input, request.Storage == "usb" ? "udisk" : "emmc", name, token);
            if (await files.DownloadAsync(path, null, null, token) != expected) return new(path, false, "failed", "上传后回读与本地文件不一致。");
            return new(path, false);
        }
    }

    private static void CheckTarget(PrinterStorage storage, StorageRequest request)
    {
        var target = storage.Targets.SingleOrDefault(t => t.Id == request.Storage);
        if (target?.Available != true || !target.Writable.Any(s => request.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("指定存储当前不可用或不支持此文件。");
        if (request.Name != Path.GetFileName(request.Name) || request.Name.IndexOfAny(['/', '\\']) >= 0 || request.Name.Any(char.IsControl))
            throw new InvalidOperationException("无效的设备文件名。");
    }

    internal static string Candidate(string name, int suffix)
    {
        if (suffix == 0) return name;
        int index = name.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase) ? name.Length - 10 : name.LastIndexOf('.');
        return name.Insert(index, "_" + suffix.ToString(CultureInfo.InvariantCulture));
    }
}
