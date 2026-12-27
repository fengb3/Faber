using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    private bool interrupted;
    private bool afterIdle;
    private bool unconfirmedActive;
    private bool provisionalIdentity;
    private int? verifiedStop;
    private bool numberGap;
    private bool sawActive;
    private bool sawSwitch;
    private string? observedTask;
    private int? observedPlate;
    private string? observedTitle;
    private string? observedFile;
    internal int? JobPlate => plateId is > 0 ? plateId : null;
    internal string? JobTitle => subtaskName;
    internal string? JobFile => gcodeFile;
    internal bool HasJobFault => IsJobFault(JobError);
    private static bool IsJobFault(int? code) => code is 0x03004000 or 0x03004002 or 0x05004003;
    private static bool IsCancellation(int? code) => code is 0x0300400C or 0x0500400E;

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

    // Only documented aliases for a plate member are equivalent. Other directories matter.
    private static string? CanonicalFile(string? file)
    {
        if (file is null) return null;
        const string prefix = "Metadata/";
        const string absolute = "/data/Metadata/";
        string member = file;
        if (file.StartsWith(absolute, StringComparison.Ordinal)) member = file[absolute.Length..];
        else if (file.StartsWith(prefix, StringComparison.Ordinal)) member = file[prefix.Length..];
        return MemberPlate(member).HasValue ? member : file;
    }

    private static int? MemberPlate(string? member) =>
        member is { Length: > 12 } && member.StartsWith("plate_", StringComparison.Ordinal)
            && member.EndsWith(".gcode", StringComparison.Ordinal)
            && int.TryParse(member.AsSpan()[6..^6], NumberStyles.None, CultureInfo.InvariantCulture, out int plate)
            && plate > 0 ? plate : null;

    private int? KnownPlate => observedPlate ?? MemberPlate(observedFile);

    private static int? ReportPlate(JsonElement print) =>
        ReadInt(print, "plate_idx", null) is > 0 and var plate
            ? plate : MemberPlate(CanonicalFile(ReadString(print, "gcode_file", null)));

    private JobDetails JobDetailsFor(PrinterSnapshot status, bool isX2D)
    {
        var partial = status.State == "FAILED" ? "partialStop" : "partialFinish";
        var details = pendingEnd is null ? CurrentJob(status, isX2D)
            : new JobDetails("unknown", JobPlate, null, null, partial);
        if (!isX2D) return details;
        var pending = pendingEnd;
        return ScopeEnds(details) with
        {
            Constraints = new(observedTitle ?? pending?.Title, KnownPlate ?? pending?.Plate,
                ProjectKey(observedFile ?? pending?.File), interrupted || (pendingEnds.Count == 1 && pending?.Changed == true), numberGap)
            {
                AfterIdle = afterIdle && status.State != "IDLE"
            }
        };
    }

    private static string? ProjectKey(string? file) =>
        file is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file)));

    // Watch keeps display deltas across a number change. Correlation cannot inherit them.
    private JobDetails? WatchDetails(JsonElement print, bool full, string? previousTask)
    {
        if (!Watching || model?.Id != "N6" || Latest is null) return null;
        bool reset = full || previousTask != Latest.DeviceTaskId;
        if (Latest.State == "IDLE") return new("idle", null, null, null, null);
        var previous = reset ? null : WatchJob?.Constraints;
        var title = ReadString(print, "subtask_name", previous?.Title);
        var plate = ReadInt(print, "plate_idx", previous?.Plate);
        var key = print.TryGetProperty("gcode_file", out _) ? ProjectKey(CanonicalFile(gcodeFile)) : previous?.ProjectKey;
        return new("unknown", null, null, null, null)
        {
            Constraints = new(title, plate is > 0 ? plate : null, key, false, Latest.DeviceTaskId is null)
        };
    }

    private JobDetails CurrentJob(PrinterSnapshot status, bool isX2D)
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
        if (unconfirmedActive || (afterIdle && !hasJobBaseline && JobActive(status.State) == true))
            return new("unknown", null, null, null, null);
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
        // A missing optional field invalidates the live skip list. It cannot retract
        // an already verified stop, or turn a delta-only cause into a verified one.
        var evidence = EndEvidence(state);
        if ((sawFullEnd || verifiedStop.HasValue) && evidence == "conflict")
            return new("ended", plate, null, JobError, "conflict");
        if (verifiedStop.HasValue && evidence is "cancel" or "fault")
            return new("ended", plate, null, verifiedStop, evidence);
        return new("unknown", plate, null, null, state == "FAILED" ? "partialStop" : "partialFinish");
    }

    private int? ReportedError(string? evidence) =>
        evidence is "fault" or "cancel" && JobError is null or 0 ? terminalError : JobError;

    // Temperature-only deltas before the first task report are not identity gaps.
    private bool MissingJobNumber(JsonElement print, PrinterSnapshot status) =>
        status.DeviceTaskId is null && (print.TryGetProperty("task_id", out _) || status.State is not null
        || subtaskName is not null || JobPlate is not null || gcodeFile is not null);

    private void TrackJob(JsonElement print, PrinterSnapshot status, bool full, bool changed, bool switched)
    {
        numberGap |= MissingJobNumber(print, status);
        if (full) hasJobBaseline = status.DeviceTaskId is not null && status.State != "IDLE" && JobActive(status.State).HasValue;
        else if (changed || status.State == "IDLE") hasJobBaseline = false;
        if (full || status.State is not null) provisionalIdentity = false;
        else if (observedTask is null && status.DeviceTaskId is not null) provisionalIdentity = true;
        TrackTerminalStates(status, switched, full);
    }

    private void ChangeProject(PrinterSnapshot status, bool idle)
    {
        // Idle is a positive boundary. Only switches *after* it can invalidate
        // the next active project, even when the device reuses the same number.
        bool lateEnd = !sawActive && !sawFullEnd && (sawStop || sawFinish)
            && DifferentNumberOrPlate(status.DeviceTaskId, JobPlate);
        if (idle)
        {
            afterIdle = true;
            numberGap = false;
            interrupted = false;
            sawSwitch = false;
        }
        else if (!lateEnd)
        {
            interrupted |= sawActive || sawSwitch || sawFullEnd
                || (observedTask == status.DeviceTaskId && (observedFile is not null || observedTitle is not null));
            sawSwitch = true;
        }
        ClearIdentity();
        sawActive = false;
    }

    private void ClearIdentity()
    {
        provisionalIdentity = false;
        observedTask = null;
        observedPlate = null;
        observedTitle = null;
        observedFile = null;
    }

    // A pushall replaces readings, but cannot erase a contradictory delta for the same print.
    private void TrackTerminalStates(PrinterSnapshot status, bool switched, bool full)
    {
        bool active = JobActive(status.State) == true;
        bool idle = status.State == "IDLE";
        if (full || idle || switched || !active) unconfirmedActive = false;
        if (idle || switched) ChangeProject(status, idle);
        if (switched || idle || active)
        {
            sawStop = false;
            sawFinish = false;
            sawFullEnd = false;
            sawCancellation = false;
            sawFault = false;
            terminalError = null;
            verifiedStop = null;
        }
        if (idle) return;
        if (status.DeviceTaskId is null)
        {
            // Retain contradictions, but an unnumbered stop cannot prove a reason.
            terminalError = null;
            verifiedStop = null;
            sawFullEnd = false;
            return;
        }
        sawActive |= active;
        observedTask = status.DeviceTaskId;
        observedPlate ??= JobPlate;
        observedTitle ??= subtaskName;
        observedFile ??= CanonicalFile(gcodeFile);
        if (status.State is not ("FAILED" or "FINISH")) return;
        sawFullEnd |= full;
        sawStop |= status.State == "FAILED";
        sawFinish |= status.State == "FINISH";
        // Only documented X2D print_error values count, never HMS or command replies.
        // Keep the raw latest code separate from the cumulative reason.
        bool canceled = IsCancellation(JobError);
        if (canceled || HasJobFault) terminalError = JobError;
        if (hasJobBaseline && status.State == "FAILED") verifiedStop = terminalError;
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

    private bool DifferentNumberOrPlate(string? task, int? plate) =>
        observedTask is not null && task is not null && (observedTask != task
            || (KnownPlate.HasValue && plate is > 0 && KnownPlate != plate));

    // Missing optional fields do not retract a previously verified constraint.
    private bool ProjectChanged(JsonElement print, string? task) =>
        observedTask is not null && task is not null &&
        (DifferentNumberOrPlate(task, ReportPlate(print))
            || (observedTitle is not null && ReadString(print, "subtask_name", null) is { } title && title != observedTitle)
            || (observedFile is not null && ReadString(print, "gcode_file", null) is { } file && CanonicalFile(file) != observedFile));

    private string? PreviousEnd(string? task, bool full, bool switched) =>
        !full && !switched && task is not null && task == observedTask && task == Latest?.DeviceTaskId
            && Latest.State is "FAILED" or "FINISH" ? Latest.State : null;

    private bool InvalidatesJobBaseline(JsonElement print) =>
        Latest?.State == "IDLE" || ReadString(print, "gcode_state", null) == "IDLE"
        || ProjectFieldsChanged(print);

    private bool CommandJobChanged(JsonElement print, string? task) =>
        task != Latest?.DeviceTaskId || (task is null && print.TryGetProperty("task_id", out _))
        || (printType is not null && ReadString(print, "print_type", printType) != printType)
        || ProjectFieldsChanged(print);

    private bool ProjectFieldsChanged(JsonElement print) =>
        (plateId.HasValue && ReadInt(print, "plate_idx", plateId) != plateId)
        || (subtaskName is not null && ReadString(print, "subtask_name", subtaskName) != subtaskName)
        || (gcodeFile is not null && FileChanged(print));

    private bool FileChanged(JsonElement print)
    {
        var next = ReadString(print, "gcode_file", gcodeFile);
        return IncludeJob || ForJobCommands ? CanonicalFile(next) != CanonicalFile(gcodeFile) : next != gcodeFile;
    }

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
            || FileChanged(print)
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
        if (ConflictingPlatePath) throw new InvalidOperationException("当前任务的盘号与工程路径不一致。");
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
