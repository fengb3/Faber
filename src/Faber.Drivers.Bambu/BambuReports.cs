using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed partial class BambuReports
{
    private static readonly string[] StatusFields =
    [
        "gcode_state", "subtask_name", "gcode_file", "mc_percent", "layer_num", "total_layer_num",
        "mc_remaining_time", "nozzle_temper", "bed_temper",
    ];

    private static readonly string[] ReportFields =
    [
        "job_attr", "s_obj", "plate_idx", "print_type", "support_bed_leveling", "support_timelapse", "aux", "task_id",
        .. StatusFields, "bed_target_temper", "chamber_temper", "ctt",
        "ams", "lights_report", "home_flag", "print_error", "mc_print_error_code", "hms",
        "support_chamber", "support_chamber_temp_display", "support_chamber_temp_edit",
        "bed_temp_range", "nozzle_temp_range", "support_chamber_temp_edit_range",
    ];

    private static readonly string[] DeviceFields = ["nozzle", "extruder", "bed_temp", "ctc", "airduct"];

    private readonly string? devicePrefix;
    private readonly BambuAirduct airduct = new();
    private readonly BambuLights lights = new();
    private readonly BambuErrors errors = new();
    private readonly List<AlertReport> alertReports = [];
    private List<AlertReport>? ProbeReports => IncludeJob ? alertReports : null;
    private BambuHardware hardware = new();
    private BambuMotion motion = new();
    private BambuModel? model;
    private ulong functions;
    private bool hasFullReadings;
    private bool hasJobBaseline;
    private string? subtaskName;
    private string? gcodeFile;

    public BambuReports(string? deviceId = null)
    {
        devicePrefix = deviceId is { Length: >= 3 } ? deviceId[..3] : null;
        model = BambuModels.Resolve(null, devicePrefix);
    }

    // Single-read status probes establish their own task baseline. Continuous CLI
    // watches retain their existing delta and control semantics.
    internal bool IncludeJob { get; init; }
    internal bool Watching { get; init; }
    internal bool ForJobCommands { get; init; }
    internal JobDetails? WatchJob { get; private set; }
    internal BambuCameraState Cameras { get; } = new();
    public PrinterSnapshot? Latest { get; private set; }
    internal long FullRevision { get; private set; }
    public bool HasFullReport { get; private set; }
    internal bool SupportsAxisControl => (functions & (1UL << 38)) != 0;
    internal bool SupportsBedControl => (functions & (1UL << 39)) != 0;
    internal int? GetExtruderIndex(string target) => hardware.GetExtruderIndex(target);

    public bool Merge(ReadOnlySequence<byte> payload, DateTimeOffset receivedAt, bool allowCameraOnly = true, bool strict = false,
        Action? invalidStatus = null)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = !strict });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("print", out var print)
                || print.ValueKind != JsonValueKind.Object)
                return false;

            if (print.TryGetProperty("command", out var command)
                && (command.ValueKind != JsonValueKind.String || !command.ValueEquals("push_status")))
                return false;

            // Some command replies omit the command name. Never treat them as control observations.
            if ((strict || invalidStatus is not null) && command.ValueKind == JsonValueKind.Undefined && BambuControlReceipt.HasReceiptFields(print))
                return false;

            bool full = IsFullReport(print, command, strict);
            if (strict && full)
            {
                // An empty, metadata-only or camera-only replacement must not carry
                // forward the previous report's idle, homing or other preconditions.
                HasFullReport = false;
                hasFullReadings = false;
            }
            bool merged = MergePrint(print, full, receivedAt, allowCameraOnly);
            if (invalidStatus is not null && InvalidStatus(print, command, merged))
                invalidStatus();
            return merged;
        }
        catch (JsonException) when (!strict)
        {
            // A later usable live report can still complete this request.
            invalidStatus?.Invoke();
            return false;
        }
    }

    private bool InvalidStatus(JsonElement print, JsonElement command, bool merged) =>
        (!merged && command.ValueKind == JsonValueKind.String)
        || (Latest is { State: null } snapshot && !HasPartialStatus(snapshot)
            && StatusFields.Any(name => print.TryGetProperty(name, out _)));

    internal static bool HasPartialStatus(PrinterSnapshot snapshot) =>
        snapshot.JobName is not null || snapshot.ProgressPercent is not null || snapshot.Layer is not null
        || snapshot.TotalLayers is not null || snapshot.RemainingMinutes is not null
        || snapshot.NozzleCelsius is not null || snapshot.BedCelsius is not null;

    private static bool IsFullReport(JsonElement print, JsonElement command, bool strict)
    {
        // Legacy push_status messages omit msg. An explicit unknown kind cannot establish a full baseline.
        if (!print.TryGetProperty("msg", out _))
            return command.ValueKind == JsonValueKind.String;
        var kind = ReadInt(print, "msg", null);
        if (strict && kind is not (0 or 1))
            throw new JsonException("无法识别状态报告类型。");
        return kind == 0;
    }

    private bool MergePrint(JsonElement print, bool full, DateTimeOffset receivedAt, bool allowCameraOnly)
    {
        // Model metadata belongs to the connection and may arrive without any live fields.
        bool modelChanged = MergeModel(print);
        bool hasFunctions = MergeFunctions(print);
        bool hasReadings = HasReportData(print);
        bool hasCamera = print.TryGetProperty("ipcam", out var camera);
        if (!hasReadings && !hasCamera)
            return modelChanged || hasFunctions;

        // A malformed camera update still revokes the current source. Only valid camera
        // objects can satisfy discovery or a camera-only query without other readings.
        bool validReport = hasReadings || camera.ValueKind == JsonValueKind.Object;
        Cameras.Merge(print, full && validReport);
        TrackSections(print);
        if (!hasReadings && (!allowCameraOnly || !validReport))
            return true;

        HasFullReport |= full;
        // A standalone camera update has no new watch readings, even when it
        // replaces the complete camera state.
        if (!hasReadings)
        {
            Latest = Latest is null
                ? new PrinterSnapshot(null, null, null, null, null, null, null, null, receivedAt)
                : Latest with { ObservedAt = receivedAt };
            return true;
        }

        hasFullReadings |= full;
        if (full && !hasFunctions)
            functions = 0;
        var previousProject = ProjectFields;
        MergeReadings(print, full, receivedAt);
        WatchJob = WatchDetails(print, full, previousProject.Id);
        if (ProjectFields != previousProject) projectRevision++;
        if (full) FullRevision++;
        return true;
    }

    public PrinterObservation Observe(string[] sections) => Observe(sections, probe: false);

    private PrinterObservation Observe(string[] sections, bool probe)
    {
        var status = Latest ?? throw new InvalidOperationException("打印机尚未提供报告。");
        var builder = new SnapshotBuilder(status.ObservedAt.ToString("O", CultureInfo.InvariantCulture));
        bool isX2D = model?.Id == "N6";
        if (sections.Length == 0)
        {
            SetDiscovery(builder, isX2D);
            return builder.Build();
        }

        if (sections.Contains("status", StringComparer.Ordinal))
            builder.Root.Add(FaberComponents.PrintStatus, StatusFor(status, probe, isX2D));

        var chamberNode = hardware.AddEntities(builder, sections);
        airduct.AddEntities(builder, sections, model, chamberNode);
        if (sections.Contains("lights", StringComparer.Ordinal))
            lights.AddEntities(builder);
        if (sections.Contains("motion", StringComparer.Ordinal))
            motion.AddEntities(builder, status.State);
        AddErrors(builder, sections);
        if (sections.Contains("cameras", StringComparer.Ordinal))
            Cameras.AddEntities(builder);
        if (!probe) GetControls(sections)?.Attach(builder);

        foreach (string section in sections.Distinct(StringComparer.Ordinal))
            builder.SetCoverage(section, section switch
            {
                "status" => status.State is null ? "partial" : "complete",
                "toolheads" => HardwareCoverage(hardware.ToolheadCoverage, isX2D),
                "feeders" => HardwareCoverage(hardware.FeederCoverage, isX2D),
                "temperatures" => TemperatureCoverage(),
                "fans" => airduct.FanCoverage(model),
                "chamber" => airduct.ChamberCoverage,
                "lights" => lights.Coverage,
                "motion" => "partial",
                "errors" => errors.Coverage,
                "cameras" => Cameras.Coverage,
                _ => "unsupported",
            });
        return builder.Build();
    }

    // A file fallback is useful for display but must not look like a changed task title.
    private PrintStatus StatusFor(PrinterSnapshot status, bool probe, bool isX2D) =>
        new(status.State, probe && isX2D ? subtaskName : status.JobName,
            status.ProgressPercent, status.Layer, status.TotalLayers, status.RemainingMinutes,
            status.NozzleCelsius, status.BedCelsius, status.DeviceTaskId, JobActive(status.State))
        {
            Job = IncludeJob ? JobDetailsFor(status, isX2D) : WatchJob
        };

    private void AddErrors(SnapshotBuilder builder, string[] sections)
    {
        if (sections.Contains("errors", StringComparer.Ordinal))
        {
            errors.AddEntities(builder);
            if (IncludeJob && sections.Contains("status", StringComparer.Ordinal))
                builder.Root.Add(FaberComponents.Alerts, errors.Probe(alertReports));
        }
    }

    // Use only the current connection's printer baseline. A camera-only pushall
    // or a status delta does not establish a complete preflight.
    internal BambuControls? GetControls(string[] sections)
    {
        if (model is not { Id: "N6" } || !hasFullReadings)
            return null;

        var controls = new BambuControls(Latest?.State);
        bool temperatures = sections.Contains("temperatures", StringComparer.Ordinal);
        bool chamber = sections.Contains("chamber", StringComparer.Ordinal);
        if (temperatures)
            controls.AddTemperatures(hardware);
        if (chamber || (temperatures && hardware.HasChamberTemperature))
            controls.AddChamber(airduct, model, hardware, chamber);
        if (sections.Contains("fans", StringComparer.Ordinal))
            controls.AddFans(airduct, model);
        if (sections.Contains("lights", StringComparer.Ordinal))
            controls.AddLights(lights);
        if (sections.Contains("motion", StringComparer.Ordinal))
            controls.AddMotion(motion, SupportsAxisControl);
        return controls;
    }

    private bool MergeFunctions(JsonElement print)
    {
        if (!print.TryGetProperty("fun", out var field))
            return false;
        functions = 0;
        if (field.ValueKind != JsonValueKind.String)
            return true;
        var hex = field.GetString().AsSpan();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];
        _ = ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out functions);
        return true;
    }

    private void MergeReadings(JsonElement print, bool full, DateTimeOffset receivedAt)
    {
        var task = ReadTaskId(print, full ? null : Latest?.DeviceTaskId);
        if (RouteEndDelta(print, task, full))
        {
            // Preserve independent readings without advancing the job or its timestamp.
            var current = Latest ?? new PrinterSnapshot(null, null, null, null, null, null, null, null, receivedAt);
            Latest = current with
            {
                NozzleCelsius = ReadTemperature(print, "nozzle_temper", current.NozzleCelsius),
                BedCelsius = ReadTemperature(print, "bed_temper", current.BedCelsius)
            };
            MergeComponents(print, full, receivedAt);
            return;
        }
        bool discarded = SelectEndEvidence(print, task, full);
        bool switched = ProjectChanged(print, task);
        bool changed = IncludeJob && (discarded || switched || task != Latest?.DeviceTaskId || InvalidatesJobBaseline(print));
        // A watch may keep display fields across tasks. A command must establish
        // state, permission and project evidence again, even on an ID-only delta.
        bool reset = full || changed || (ForJobCommands && CommandJobChanged(print, task));
        MergeJob(print, full, reset);
        var previous = reset ? null : Latest;
        var temperatures = full ? null : Latest;
        subtaskName = ReadString(print, "subtask_name", reset ? null : subtaskName);
        gcodeFile = ReadString(print, "gcode_file", reset ? null : gcodeFile);
        Latest = new PrinterSnapshot(
            ReadString(print, "gcode_state", previous?.State ?? PreviousEnd(task, full, switched)),
            subtaskName ?? gcodeFile,
            ReadInt(print, "mc_percent", previous?.ProgressPercent, 100),
            ReadInt(print, "layer_num", previous?.Layer),
            ReadInt(print, "total_layer_num", previous?.TotalLayers),
            ReadInt(print, "mc_remaining_time", previous?.RemainingMinutes),
            ReadTemperature(print, "nozzle_temper", temperatures?.NozzleCelsius),
            ReadTemperature(print, "bed_temper", temperatures?.BedCelsius),
            receivedAt) { DeviceTaskId = task };

        if (IncludeJob && pendingEnd is null)
            TrackJob(print, Latest, full, changed, switched);
        DiscardConflictingLayer();
        MergeComponents(print, full, receivedAt);
    }

    private void MergeComponents(JsonElement print, bool full, DateTimeOffset receivedAt)
    {
        if (full)
        {
            hardware = new BambuHardware();
            motion = new BambuMotion();
        }

        hardware.Merge(print, full);
        airduct.Merge(print, full);
        lights.Merge(print, full);
        motion.Merge(print);
        errors.Merge(print, receivedAt, full, ProbeReports);
    }

    // X2D can explicitly report the preceding print's last layer on a new
    // multi-layer job. Do not synthesize zero or carry the contradiction into deltas.
    private void DiscardConflictingLayer()
    {
        if (model?.Id == "N6" && Latest is { State: "RUNNING" or "PREPARE" or "SLICING", ProgressPercent: 0, TotalLayers: > 1 }
            && Latest.Layer == Latest.TotalLayers)
            Latest = Latest with { Layer = null };
    }

    private void SetDiscovery(SnapshotBuilder builder, bool isX2D)
    {
        List<string> available = ["status"];
        AddWhenSupported("toolheads", hardware.ToolheadCoverage != "unsupported");
        AddWhenSupported("feeders", hardware.FeederCoverage != "unsupported");
        AddWhenSupported("temperatures", hardware.HasTemperatureEvidence);
        AddWhenSupported("fans", airduct.HasFans || model?.FanMappings.Count > 0);
        AddWhenSupported("chamber", hardware.HasChamberTemperature || airduct.HasChamberEvidence(model));
        AddWhenSupported("lights", lights.HasEvidence);
        AddWhenSupported("motion", motion.HasEvidence);
        AddWhenSupported("errors", errors.HasEvidence);
        AddWhenSupported("cameras", Cameras.HasEvidence);
        if (isX2D) available.AddRange(["storage", "print-options"]);
        builder.SetAvailableSections(available.ToArray(), isX2D && HasFullReport ? "complete" : "partial");

        void AddWhenSupported(string section, bool hasEvidence)
        {
            if (isX2D || hasEvidence)
                available.Add(section);
        }
    }

    private string TemperatureCoverage()
    {
        var chamber = airduct.ChamberCapabilities(model);
        bool expectsChamberTemperature = chamber.SupportsChamber != false
            && (chamber.SupportsChamberTemperatureDisplay == true || chamber.SupportsChamberTemperatureEdit == true);
        return expectsChamberTemperature && !hardware.HasChamberTemperature
            ? "partial"
            : hardware.TemperatureCoverage;
    }

    private static string HardwareCoverage(string coverage, bool isX2D) =>
        isX2D && coverage == "unsupported" ? "partial" : coverage;

    private bool MergeModel(JsonElement print)
    {
        if (!print.TryGetProperty("printer_type", out var field))
            return false;

        var previous = model;
        var type = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        model = string.IsNullOrWhiteSpace(type) ? null : BambuModels.Resolve(type, devicePrefix);
        return !ReferenceEquals(previous, model);
    }

    private static bool HasReportData(JsonElement print) =>
        ReportFields.Any(name => print.TryGetProperty(name, out _))
        || (print.TryGetProperty("device", out var device) && device.ValueKind == JsonValueKind.Object
            && DeviceFields.Any(name => device.TryGetProperty(name, out _)));

    internal static bool? JobActive(string? state) => state switch
    {
        "RUNNING" or "PAUSE" or "PREPARE" or "SLICING" => true,
        "IDLE" or "FINISH" or "FAILED" => false,
        _ => null,
    };

    private static string? ReadTaskId(JsonElement print, string? previous)
    {
        if (!print.TryGetProperty("task_id", out var field)) return previous;
        string value = field.ToString();
        return ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0 ? value : null;
    }

    private static string? ReadString(JsonElement print, string name, string? previous)
    {
        if (!print.TryGetProperty(name, out var field))
            return previous;
        var value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? ReadInt(JsonElement print, string name, int? previous, int maximum = int.MaxValue)
    {
        if (!print.TryGetProperty(name, out var field))
            return previous;
        return int.TryParse(field.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= 0 && value <= maximum ? value : null;
    }

    private static double? ReadTemperature(JsonElement print, string name, double? previous) =>
        print.TryGetProperty(name, out var field) ? BambuHardware.ParseTemperature(field) : previous;
}
