using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Faber.Sdk;

/// <summary>Identifies a component schema and provides its AOT-compatible payload serializer.</summary>
public sealed record ComponentDefinition<T>(string Type, int Version, JsonTypeInfo<T> JsonType);

/// <summary>The standard component schemas shared across drivers.</summary>
public static class FaberComponents
{
    /// <summary>Whole-printer status on the root entity.</summary>
    public static readonly ComponentDefinition<PrintStatus> PrintStatus = new("faber.print-status", 1, ComponentJson.Default.PrintStatus);
    /// <summary>Ordered source observations within a single probe.</summary>
    public static readonly ComponentDefinition<ProbeAlerts> Alerts = new("faber.alerts", 1, ComponentJson.Default.ProbeAlerts);
    /// <summary>A camera including its current access conditions.</summary>
    public static readonly ComponentDefinition<PrinterCamera> Camera = new("faber.camera", 1, ComponentJson.Default.PrinterCamera);
    /// <summary>Writable properties and one-shot actions on this entity.</summary>
    public static readonly ComponentDefinition<PrinterControls> Controls = new("faber.controls", 1, ComponentJson.Default.PrinterControls);
    /// <summary>A print head.</summary>
    public static readonly ComponentDefinition<Marker> Toolhead = new("faber.toolhead", 1, ComponentJson.Default.Marker);
    /// <summary>A nozzle.</summary>
    public static readonly ComponentDefinition<Marker> Nozzle = new("faber.nozzle", 1, ComponentJson.Default.Marker);
    /// <summary>A measured temperature on the associated entity.</summary>
    public static readonly ComponentDefinition<Temperature> Temperature = new("faber.temperature", 1, ComponentJson.Default.Temperature);
    /// <summary>A filament feeder.</summary>
    public static readonly ComponentDefinition<Marker> Feeder = new("faber.filament-feeder", 1, ComponentJson.Default.Marker);
    /// <summary>A filament slot in a feeder.</summary>
    public static readonly ComponentDefinition<FilamentSlot> Slot = new("faber.filament-slot", 1, ComponentJson.Default.FilamentSlot);
}

/// <summary>Helpers for building entities from named component schemas.</summary>
public static class NodeExtensions
{
    /// <summary>Attaches a component to an existing entity.</summary>
    public static void Add<T>(this SnapshotBuilder.Node node, ComponentDefinition<T> definition, T value) =>
        node.Add(definition.Type, definition.Version, value, definition.JsonType);

    /// <summary>Creates a contained entity and attaches a component.</summary>
    public static SnapshotBuilder.Node AddChild<T>(
        this SnapshotBuilder.Node parent, string id, ComponentDefinition<T> definition, T value)
    {
        var node = parent.AddChild(id);
        node.Add(definition, value);
        return node;
    }

    /// <summary>Creates a contained entity carrying a marker.</summary>
    public static SnapshotBuilder.Node AddChild(
        this SnapshotBuilder.Node parent, string id, ComponentDefinition<Marker> definition) =>
        parent.AddChild(id, definition, new Marker());
}

/// <summary>A component that identifies the kind of an entity without additional properties.</summary>
[SuppressMessage("Major Code Smell", "S2094", Justification = "The marker component's wire payload is an empty JSON object.")]
public sealed record Marker;

/// <summary>One camera. Unknown readings are null and operation flags are true only when the driver permits them.</summary>
public sealed record PrinterCamera(string? Name, string? Resolution, bool? Current, bool? Available,
    bool Snapshot, bool Live, string? Reason);

/// <summary>A measured temperature in degrees Celsius.</summary>
public sealed record Temperature(double Celsius);

/// <summary>Filament slot state. Unknown occupancy and material are independently nullable.</summary>
public sealed record FilamentSlot(bool? Occupied, string? Material, string? Color = null);

/// <summary>The printer's summary fields. Unavailable readings are null.</summary>
public sealed record PrintStatus(
    string? State, string? JobName, int? ProgressPercent, int? Layer, int? TotalLayers,
    int? RemainingMinutes, double? NozzleCelsius, double? BedCelsius,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeviceTaskId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Active = null)
{
    /// <summary>Optional job facts for this observation. Omit when unsupported.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JobDetails? Job { get; init; }
}

/// <summary>Driver-normalized phase, project, and terminal evidence. See SDK README for allowed values.</summary>
public sealed record JobDetails(string Phase, int? Plate, int[]? SkippedObjectIds, int? ErrorCode, string? EndEvidence)
{
    /// <summary>Unverified terminal deltas keyed by project. Never publish as results.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JobEndHint[]? EndHints { get; init; }

    /// <summary>Full-report evidence before considering hints. Only resolve with a verified plate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EndEvidenceWithoutHints { get; init; }

    /// <summary>Optional correlation constraints, independent of the current display fields.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JobConstraints? Constraints { get; init; }
}

/// <summary>Only normalized job identity and reason. ProjectKey must never contain a path.</summary>
public sealed record JobEndHint(string DeviceTaskId, int? Plate, string? Title, string? ProjectKey, string Evidence, int? ErrorCode);

/// <summary>Verified project constraints and discontinuities within one observation. Never include a file path.</summary>
public sealed record JobConstraints(string? Title, int? Plate, string? ProjectKey, bool Interrupted, bool NumberGap)
{
    /// <summary>An explicit idle report preceded this sample in the same observation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AfterIdle { get; init; }
}

/// <summary>Supported sources and their readings, in arrival order. Omission in a delta means unchanged.</summary>
public sealed record ProbeAlerts(string[] Sources, AlertReport[] Reports);

/// <summary>Only complete reports can confirm the absence of a code.</summary>
public sealed record AlertReport(string Source, DateTimeOffset ObservedAt, bool Complete, AlertCode[] Active);

/// <summary>Raw alert identity within one source.</summary>
public sealed record AlertCode(long Code, uint? Attr = null);

/// <summary>Source-generated JSON metadata for the standard v1 component payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProbeAlerts))]
[JsonSerializable(typeof(Marker))]
[JsonSerializable(typeof(PrinterCamera))]
[JsonSerializable(typeof(PrinterControls))]
[JsonSerializable(typeof(PrintStatus))]
[JsonSerializable(typeof(Temperature))]
[JsonSerializable(typeof(FilamentSlot))]
public partial class ComponentJson : JsonSerializerContext;
