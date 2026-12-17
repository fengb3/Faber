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
    private bool sawStop;
    private bool sawFinish;
    private bool sawFullEnd;
    private bool sawCancellation;
    private bool sawFault;
    private int? terminalError;
    private string? terminalTask;
    private int? terminalPlate;
    private string? terminalTitle;
    private string? terminalFile;
    internal int? JobPlate => plateId is > 0 ? plateId : null;
    internal string? JobTitle => subtaskName;
    internal string? JobFile => gcodeFile;
    internal bool HasJobFault => JobError is 0x03004000 or 0x03004002 or 0x05004003;

    internal bool ConflictingPlatePath
    {
        get
        {
            if (JobPlate is null || gcodeFile is null) return false;
            const string prefix = "plate_";
            const string suffix = ".gcode";
            var member = Path.GetFileName(gcodeFile);
            return member.StartsWith(prefix, StringComparison.Ordinal) && member.EndsWith(suffix, StringComparison.Ordinal)
                && int.TryParse(member.AsSpan()[prefix.Length..^suffix.Length], NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                && index != JobPlate;
        }
    }

    internal int? JobError { get; private set; }
    private bool? hasTimelapse;
    private int? levelingModes;
    private bool timelapseKit;
    private int? cardState;

    internal bool ReadyForJobs => HasFullReport && hasFullReadings && model?.Id == "N6";
    internal int[]? Skipped => skipped;
    internal bool CanSkip => (functions & (1UL << 49)) != 0;

    private JobDetails JobDetailsFor(PrinterSnapshot status, bool isX2D)
    {
        string phase = status.State switch
        {
            "IDLE" => "idle",
            "PREPARE" or "SLICING" => "preparing",
            "RUNNING" => "running",
            "PAUSE" => "paused",
            "FINISH" or "FAILED" => "ended",
            _ => "unknown"
        };
        if (!isX2D || status.DeviceTaskId is null || phase is "idle" or "unknown")
            return new(phase, null, null, null, null);

        // An explicit plate can disprove identity even without a usable full report.
        int? plate = JobPlate;
        if (!hasJobBaseline && phase == "ended") return PartialEnd(status.State, plate);
        if (!hasJobBaseline) return new(phase, plate, null, null, null);

        bool project = printType == "local" && subtaskName is not null && PlateMatches();
        var evidence = EndEvidence(status.State);
        return new(phase, plate, project ? skipped : null, ReportedError(evidence), evidence);
    }

    private JobDetails PartialEnd(string? state, int? plate)
    {
        // Losing the live project baseline hides skips and prevents positive conclusions.
        // A full end already seen in this probe still allows us to report a contradiction.
        if (sawFullEnd && EndEvidence(state) == "conflict")
            return new("ended", plate, null, JobError, "conflict");
        return new("unknown", plate, null, null, state == "FAILED" ? "partialStop" : "partialFinish");
    }

    private int? ReportedError(string? evidence) =>
        evidence is "fault" or "cancel" && JobError is null or 0 ? terminalError : JobError;

    // A pushall replaces readings, but cannot erase a contradictory delta for the same print.
    private void TrackTerminalStates(PrinterSnapshot status, bool switched, bool full)
    {
        if (switched || status.State == "IDLE" || JobActive(status.State) == true)
        {
            sawStop = false;
            sawFinish = false;
            sawFullEnd = false;
            sawCancellation = false;
            sawFault = false;
            terminalError = null;
            terminalTask = null;
            terminalPlate = null;
            terminalTitle = null;
            terminalFile = null;
        }
        if (status.DeviceTaskId is null)
        {
            // Previous reasons may still contradict a later report of this number,
            // but neither they nor an unnumbered code can confirm a new result.
            terminalError = null;
            sawFullEnd = false;
            return;
        }
        bool ended = status.State is "FAILED" or "FINISH";
        if (ended || terminalTask is not null)
        {
            terminalTask = status.DeviceTaskId;
            terminalPlate ??= JobPlate;
            terminalTitle ??= subtaskName;
            terminalFile ??= gcodeFile;
        }
        if (!ended) return;
        sawFullEnd |= full;
        sawStop |= status.State == "FAILED";
        sawFinish |= status.State == "FINISH";
        // Only documented X2D print_error values count, never HMS or command replies.
        // Keep the raw latest code separate from the cumulative reason.
        bool canceled = JobError is 0x0300400C or 0x0500400E;
        if (canceled || HasJobFault) terminalError = JobError;
        sawCancellation |= canceled;
        sawFault |= HasJobFault;
    }

    private string? EndEvidence(string? state)
    {
        if ((sawStop && sawFinish) || (sawCancellation && sawFault)) return "conflict";
        return state switch
        {
            "FINISH" => sawCancellation || sawFault ? "conflict" : "finish",
            "FAILED" when terminalError.HasValue && sawCancellation => "cancel",
            "FAILED" when terminalError.HasValue && sawFault => "fault",
            "FAILED" => "stop",
            _ => null
        };
    }

    private bool PlateMatches()
    {
        string member = string.Create(CultureInfo.InvariantCulture, $"plate_{plateId}.gcode");
        return plateId is > 0 && (gcodeFile == member || gcodeFile == "Metadata/" + member || gcodeFile == "/data/Metadata/" + member);
    }

    // Missing optional fields invalidate live readings, not a previously verified stop.
    // Compare new positive evidence to the retained identity even across a full report
    // that omitted one of the constraints.
    private bool ProjectChanged(JsonElement print, string? task) =>
        terminalTask is not null && task is not null &&
        (task != terminalTask
            || (terminalPlate.HasValue && ReadInt(print, "plate_idx", null) is > 0 and var plate && plate != terminalPlate)
            || (terminalTitle is not null && ReadString(print, "subtask_name", null) is { } title && title != terminalTitle)
            || (terminalFile is not null && ReadString(print, "gcode_file", null) is { } file && file != terminalFile));

    private string? PreviousEnd(string? task, bool full, bool switched) =>
        !full && !switched && task is not null && task == terminalTask && task == Latest?.DeviceTaskId
            && Latest.State is "FAILED" or "FINISH" ? Latest.State : null;

    private bool InvalidatesJobBaseline(JsonElement print) =>
        (plateId.HasValue && ReadInt(print, "plate_idx", plateId) != plateId)
        || (subtaskName is not null && ReadString(print, "subtask_name", subtaskName) != subtaskName)
        || (gcodeFile is not null && ReadString(print, "gcode_file", gcodeFile) != gcodeFile);

    private void MergeJob(JsonElement print, bool full, bool reset)
    {
        if (reset) jobAttributes = null;
        jobAttributes = ReadInt(print, "job_attr", full ? 0 : jobAttributes);
        // An earlier active error is not a reason for a later stop without a code.
        bool enteringEnd = IncludeJob && Latest?.State is not ("FAILED" or "FINISH")
            && ReadString(print, "gcode_state", null) is "FAILED" or "FINISH";
        JobError = ReadInt(print, "print_error", reset || enteringEnd ? null : JobError);
        printType = ReadString(print, "print_type", reset ? null : printType);
        var previousPlate = plateId;
        plateId = ReadInt(print, "plate_idx", reset ? null : plateId);
        if (reset || plateId != previousPlate
            || ReadString(print, "gcode_file", gcodeFile) != gcodeFile
            || ReadString(print, "subtask_name", subtaskName) != subtaskName)
            skipped = null;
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
        if (Latest?.DeviceTaskId is not { } task || Latest.JobName is not { } title || plateId is not > 0 || skipped is null
            || printType != "local" || gcodeFile is null || !PlateMatches())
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
        slice.RequireMatchingNozzles(hardware);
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
