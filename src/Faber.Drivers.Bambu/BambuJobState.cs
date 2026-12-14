using System.Globalization;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed record ProjectIdentity(string TaskId, string Title, int Plate, string File, long Revision);
internal sealed partial class BambuReports
{
    private long projectRevision;
    private string? printType;
    private int? plateId;
    private int? jobAttributes;
    private int[]? skipped;
    internal int? JobError { get; private set; }
    private bool? hasTimelapse;
    private int? levelingModes;
    private bool timelapseKit;
    private int? cardState;

    internal bool ReadyForJobs => HasFullReport && hasFullReadings && model?.Id == "N6";
    internal int[]? Skipped => skipped;
    internal bool CanSkip => (functions & (1UL << 49)) != 0;

    private void MergeJob(JsonElement print, bool full)
    {
        jobAttributes = ReadInt(print, "job_attr", full ? 0 : jobAttributes);
        JobError = ReadInt(print, "print_error", full ? null : JobError);
        printType = ReadString(print, "print_type", full ? null : printType);
        plateId = ReadInt(print, "plate_idx", full ? null : plateId);
        if (full) skipped = null;
        MergeOptions(print, full);
        if (print.TryGetProperty("s_obj", out var objects))
            skipped = ReadSkipped(objects);

    }

    private void MergeOptions(JsonElement print, bool full)
    {
        if (full) { hasTimelapse = null; cardState = null; timelapseKit = false; }
        // X2D full reports can omit the Studio model capability. An explicit value always wins.
        levelingModes = ReadInt(print, "support_bed_leveling", full ? model?.BedLevelingModes : levelingModes, 2);
        if (print.TryGetProperty("support_timelapse", out var supported))
            hasTimelapse = supported.ValueKind == JsonValueKind.True;
        else if (hasTimelapse is null && print.TryGetProperty("ipcam", out var camera) && camera.ValueKind == JsonValueKind.Object
            && camera.TryGetProperty("timelapse", out var timelapse))
            hasTimelapse = timelapse.ToString() is "enable" or "disable";
        if (print.TryGetProperty("home_flag", out var home))
            cardState = home.ValueKind == JsonValueKind.Number && home.TryGetInt64(out long bits) ? (int)((bits >> 8) & 3) : null;
        if (print.TryGetProperty("aux", out var aux))
        {
            bool valid = ulong.TryParse(aux.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong flags);
            cardState = valid ? (int)((flags >> 12) & 3) : null;
            timelapseKit = valid && (flags & (1UL << 26)) != 0;
        }
    }

    private static int[]? ReadSkipped(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array) return null;
        var ids = new HashSet<int>();
        foreach (var entry in array.EnumerateArray())
        {
            if (!int.TryParse(entry.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || !ids.Add(id)) return null;
        }
        return ids.ToArray();
    }

    private (string? Id, string? Title, int? Plate, string? File, string? Type, bool? Active) ProjectFields =>
        (Latest?.DeviceTaskId, Latest?.JobName, plateId, gcodeFile, printType, JobActive(Latest?.State));

    // The revision also catches a switch away and back before the next full report.
    internal bool IsCurrentProject(ProjectIdentity identity) =>
        ReadyForJobs && projectRevision == identity.Revision
        && ProjectFields == (identity.TaskId, identity.Title, identity.Plate, identity.File, "local", true);

    internal void CheckJob(string operation)
    {
        if (!ReadyForJobs) throw new InvalidOperationException("缺少 X2D 完整状态，无法预检。");
        string? state = Latest?.State;
        var active = JobActive(state) ?? throw new InvalidOperationException("无法确认打印机当前状态。");
        if (!active && operation != "start") throw new InvalidOperationException("没有正在打印的任务，操作不了");
        if (operation == "resume" && (jobAttributes is null || ((jobAttributes.Value >> 4) & 15) > 1))
            throw new InvalidOperationException("当前任务仅允许在机身上继续或无法核实恢复权限。");
        bool allowed = operation switch
        {
            "start" => !active,
            "pause" => state == "RUNNING",
            "resume" => state == "PAUSE",
            "terminate" => active,
            "objects" or "skip" => state is "RUNNING" or "PAUSE",
            _ => false,
        };
        if (!allowed) throw new InvalidOperationException($"状态 {state} 不允许此次操作。");
    }

    internal ProjectIdentity Project()
    {
        CheckJob("objects");
        string member = string.Create(CultureInfo.InvariantCulture, $"plate_{plateId}.gcode");
        if (Latest?.DeviceTaskId is not { } task || Latest.JobName is not { } title || plateId is not > 0 || skipped is null
            || printType != "local" || gcodeFile is null || (gcodeFile != member && gcodeFile != "Metadata/" + member && gcodeFile != "/data/Metadata/" + member))
            throw new InvalidOperationException("无法核实当前工程、盘号与对象清单的归属。");
        return new(task, title, plateId.Value, gcodeFile, projectRevision);
    }

    internal PrintOption[] JobOptions()
    {
        if (!ReadyForJobs) throw new InvalidOperationException("缺少 X2D 完整状态，无法发现打印选项。");
        bool idle = JobActive(Latest?.State) == false;
        string? reason = idle ? null : "机器忙或状态未知。";
        var options = new List<PrintOption>();
        if (levelingModes is 1 or 2)
        {
            string[] values = levelingModes == 2 ? ["true", "false", "auto"] : ["true", "false"];
            options.Add(new(new("bedLeveling", "enum", idle, reason, Values: values, Description: "开打前自动调平"), null));
        }
        if (hasTimelapse == true)
        {
            bool media = cardState == 1 || timelapseKit || (functions & (1UL << 28)) != 0;
            options.Add(new(new("timelapse", "boolean", idle && media, reason ?? (media ? null : "无已确认可用的延时摄影存储。"), Description: "拍摄延时摄影"), null));
        }
        return options.ToArray();
    }

    private static bool OptionValue(ControlDescriptor descriptor, string value) => descriptor.Values is { } values
        ? values.Contains(value, StringComparer.Ordinal) : bool.TryParse(value, out _);

    internal int[] Prepare(BambuSlice slice, PrintRequest request)
    {
        CheckJob("start");
        if (request.Options.Length != 0 && request.File.Name.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("裸 G-code 的启动协议未验证额外打印选项。请先清除该机选项默认值。");
        var available = JobOptions().ToDictionary(o => o.Descriptor.Name, StringComparer.Ordinal);
        foreach (var setting in request.Options)
        {
            if (!available.TryGetValue(setting.Name, out var option) || !option.Descriptor.Available || !OptionValue(option.Descriptor, setting.Value))
                throw new InvalidOperationException($"打印选项 {setting.Name} 已不可用或值无效。");
        }
        var snapshot = Observe(["feeders"]);
        var slots = snapshot.Entities.SelectMany(e => e.Components.Where(c => c.Type == FaberComponents.Slot.Type)
            .Select(c => (e.Id, Slot: JsonSerializer.Deserialize(c.PayloadJson, ComponentJson.Default.FilamentSlot)!)))
            .ToDictionary(pair => pair.Id, pair => pair.Slot, StringComparer.Ordinal);
        return slice.Map(request.Filaments, slots, request.AllowColorMismatch);
    }
}
