using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuJobs(BambuStorage storage, Func<CancellationToken, Task<BambuJobSession>> openSession) : IPrinterJobDriver, IPrinterJobObjectDriver
{
    public BambuJobs(ICurrentPrinter current, BambuStorage storage) : this(storage, token => BambuJobSession.OpenAsync(current, token)) { }

    public async Task<PrintOption[]> GetOptionsAsync(CancellationToken cancellationToken)
    {
        using var deadline = BambuStorage.Deadline(20, cancellationToken);
        using var session = await openSession(deadline.Token);
        return session.Read(reports => reports.JobOptions());
    }

    public async Task ValidateAsync(PrintRequest request, CancellationToken cancellationToken)
    {
        var slice = BambuSlice.Read(request.File, request.Plate);
        using var deadline = BambuStorage.Deadline(20, cancellationToken);
        using var session = await openSession(deadline.Token);
        session.Read(reports => reports.Prepare(slice, request));
    }

    public async Task<JobResult> StartAsync(PrintRequest request, StoredPrintFile stored, CancellationToken cancellationToken)
    {
        try
        {
            var slice = BambuSlice.Read(request.File, request.Plate);
            if (request.File.Storage != "usb" || !stored.Path.StartsWith("/media/usb0/", StringComparison.Ordinal)
                || stored.Path[12..].Contains('/')) return new("notSent", "不支持在指定路径开打。");
            using var verify = BambuStorage.Deadline(1800, cancellationToken);
            await using var files = await storage.OpenAsync(verify.Token);
            using var input = File.OpenRead(request.File.Source);
            string digest = Convert.ToHexString(await SHA256.HashDataAsync(input, verify.Token));
            if (await files.DownloadAsync(stored.Path, null, null, verify.Token) != digest)
                return new("notSent", "启动前复查发现存储文件已变化。");
            using var deadline = BambuStorage.Deadline(30, cancellationToken);
            using var session = await openSession(deadline.Token);
            bool package = stored.Path.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase);
            string name = Path.GetFileName(stored.Path);
            string title = package ? $"{name[..^10]} [{request.SubmissionId}]" : name;
            return await session.SendAsync(reports => StartCommand(reports, request, slice, stored.Path, title, package), title, deadline.Token, uniqueTitle: package && request.SubmissionId is not null);
        }
        catch (Exception ex)
        {
            return new("notSent", ex is InvalidOperationException or IOException ? ex.Message : "启动前未能核实文件、权限或设备状态。");
        }
    }

    internal static JsonObject StartCommand(BambuReports reports, PrintRequest request, BambuSlice slice, string path, string title, bool package)
    {
        var mapped = reports.Prepare(slice, request);
        JsonObject body = new() { ["command"] = package ? "project_file" : "gcode_file", ["use_ams"] = true };
        AddMapping(body, mapped);
        body["param"] = package ? string.Create(CultureInfo.InvariantCulture, $"Metadata/plate_{slice.Plate}.gcode") : path;
        if (package)
        {
            body["file"] = Path.GetFileName(path);
            body["md5"] = "from_sd_card";
            body["url"] = "file://" + path;
            body["subtask_name"] = title;
            foreach (string id in new[] { "project_id", "profile_id", "task_id", "subtask_id" }) body[id] = "0";
        }
        foreach (var option in request.Options)
        {
            if (option.Name == "timelapse") body["timelapse"] = bool.Parse(option.Value);
            if (option.Name == "bedLeveling")
            {
                body["bed_leveling"] = option.Value == "true";
                body["auto_bed_leveling"] = option.Value switch { "true" => 1, "auto" => 2, _ => 0 };
            }
        }
        return body;
    }

    private static void AddMapping(JsonObject body, int[] mapped)
    {
        var compact = new JsonArray();
        var detailed = new JsonArray();
        foreach (int slot in mapped)
        {
            compact.Add((JsonNode?)slot);
            int unit = slot switch { < 0 => 255, >= 128 => slot, _ => slot / 4 };
            int tray = slot switch { < 0 => 255, >= 128 => 0, _ => slot % 4 };
            detailed.Add((JsonNode)new JsonObject { ["ams_id"] = unit, ["slot_id"] = tray });
        }
        body["ams_mapping"] = compact;
        body["ams_mapping2"] = detailed;
    }

    public async Task<JobResult> ControlAsync(string action, CancellationToken cancellationToken)
    {
        using var deadline = BambuStorage.Deadline(25, cancellationToken);
        using var session = await openSession(deadline.Token);
        return await session.SendAsync(reports =>
        {
            reports.CheckJob(action);
            return new() { ["command"] = action == "terminate" ? "stop" : action, ["param"] = "" };
        }, null, deadline.Token);
    }

    public async Task<CurrentPlate> GetObjectsAsync(CancellationToken cancellationToken)
    {
        using var deadline = BambuStorage.Deadline(45, cancellationToken);
        using var session = await openSession(deadline.Token);
        return (await ReadPlateAsync(session, true, deadline.Token)).Plate;
    }

    public async Task<JobResult> SkipAsync(int objectId, CancellationToken cancellationToken)
    {
        using var deadline = BambuStorage.Deadline(45, cancellationToken);
        using var session = await openSession(deadline.Token);
        var (identity, plate) = await ReadPlateAsync(session, false, deadline.Token);
        return await session.SendAsync(reports => SkipCommand(reports, identity, plate, objectId), null, deadline.Token);
    }

    internal static JsonObject SkipCommand(BambuReports reports, ProjectIdentity identity, CurrentPlate plate, int objectId)
    {
        if (reports.Project() != identity || plate.Plate != identity.Plate || !reports.CanSkip)
            throw new InvalidOperationException("任务或盘已改变，或当前固件不支持跳件。");
        var ids = plate.Objects.Select(o => o.Id).ToHashSet();
        if (!reports.Skipped!.All(ids.Contains)) throw new InvalidOperationException("已跳清单与所选盘不符。");
        var remaining = plate.Objects.Where(o => !o.Skipped && !reports.Skipped!.Contains(o.Id)).ToArray();
        if (!remaining.Any(o => o.Id == objectId) || remaining.Length <= 1)
            throw new InvalidOperationException("对象不存在、已跳过或只剩最后一件。");
        return new() { ["command"] = "skip_objects", ["obj_list"] = new JsonArray(objectId) };
    }

    private async Task<(ProjectIdentity Identity, CurrentPlate Plate)> ReadPlateAsync(BambuJobSession session, bool image, CancellationToken token)
    {
        var identity = session.Read(reports => reports.Project());
        await using var files = await storage.OpenAsync(token);
        using var xml = new MemoryStream();
        await files.DownloadAsync("mem:/16", "Metadata/slice_info.config", xml, token);
        xml.Position = 0;
        var plate = BambuSlice.Plates(BambuSlice.Xml(xml)).SingleOrDefault(p => BambuSlice.PlateId(p, "index") == identity.Plate);
        if (plate is null || BambuSlice.Meta(plate, "label_object_enabled") != "true")
            throw new InvalidOperationException("当前盘没有已标记的打印件清单。");
        var objects = plate.Elements("object").Select(ReadObject).ToArray();
        var ids = objects.Select(o => o.Id).ToHashSet();
        if (ids.Count != objects.Length || ids.Count == 0) throw new InvalidOperationException("打印件清单为空或标识重复。");
        var pick = image ? await PickAsync(files, identity.Plate, ids, token) : null;
        await session.RefreshAsync(token);
        var updated = session.Read(reports =>
        {
            if (reports.Project() != identity || !reports.Skipped!.All(ids.Contains))
                throw new InvalidOperationException("读取清单期间换单或已跳标识与当前盘不符。");
            return objects.Select(o => o with { Skipped = o.Skipped || reports.Skipped!.Contains(o.Id) }).ToArray();
        });
        return (identity, new(identity.Plate, updated, pick, pick is null ? "无可核实的同盘选件图。" : null));
    }

    private static PrintObject ReadObject(XElement item)
    {
        int id = BambuSlice.ParseId((string?)item.Attribute("identify_id"));
        string? name = (string?)item.Attribute("name");
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("打印件名称缺失。");
        return new(id, name, (string?)item.Attribute("skipped") == "true");
    }

    private static async Task<ObjectImage?> PickAsync(BambuFileChannel files, int plate, HashSet<int> ids, CancellationToken token)
    {
        try
        {
            using var buffer = new MemoryStream();
            using var deadline = BambuStorage.Deadline(6, token);
            await files.DownloadAsync("mem:/16", "Metadata/pick_" + plate.ToString(CultureInfo.InvariantCulture) + ".png", buffer, deadline.Token);
            byte[] bytes = buffer.ToArray();
            return BambuPickImage.Matches(bytes, ids) ? new(Convert.ToBase64String(bytes), "左上角起，objectId = R + 256*G + 65536*B，0 为背景。") : null;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }
}
