using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuAirduct
{
    private static readonly int[] X2dFans = [1, 2, 3, 10];

    private readonly SortedDictionary<int, int?> fans = [];
    private readonly Dictionary<int, (int Minimum, int Maximum)?> fanRanges = [];
    private readonly HashSet<int> nonFans = [];
    private bool completeParts;
    private int? modeId;
    private int? subMode;
    private SortedDictionary<int, ModeControls>? modes;
    private bool completeModes;
    private bool? hasChamber;
    private bool? supportsTemperatureDisplay;
    private bool? supportsTemperatureEdit;

    public bool HasFans => fans.Count > 0;
    internal string? CurrentMode => ModeName(modeId);
    internal string[] ControlModes() => modes?.Keys.Where(id => id is 0 or 1).Select(id => ModeName(id)!).ToArray() ?? [];
    internal bool HasValidParts => completeParts;
    internal (int Minimum, int Maximum)? FanRange(int partId) => fanRanges.GetValueOrDefault(partId, (0, 100));

    public string ChamberCoverage => completeModes && modeId is int current && modes?.ContainsKey(current) == true
        ? "complete" : "partial";

    public string FanCoverage(BambuModel? model) =>
        completeParts && fans.Values.All(speed => speed.HasValue)
        && (model?.Id != "N6" || X2dFans.All(fans.ContainsKey)) ? "complete" : "partial";

    public BambuChamberCapabilities ChamberCapabilities(BambuModel? model)
    {
        var configured = model?.SupportsFdm == false ? null : model?.Chamber;
        return new(hasChamber ?? configured?.SupportsChamber,
            supportsTemperatureDisplay ?? configured?.SupportsChamberTemperatureDisplay,
            supportsTemperatureEdit ?? configured?.SupportsChamberTemperatureEdit);
    }

    public bool HasChamberEvidence(BambuModel? model) =>
        modeId.HasValue || subMode.HasValue || modes is not null || hasChamber.HasValue || supportsTemperatureDisplay.HasValue
        || supportsTemperatureEdit.HasValue || ChamberCapabilities(model) is
            { SupportsChamber: true } or { SupportsChamberTemperatureDisplay: true } or { SupportsChamberTemperatureEdit: true };

    public void Merge(JsonElement print, bool full)
    {
        hasChamber = MergeBoolean(print, "support_chamber", full, hasChamber);
        supportsTemperatureDisplay = MergeBoolean(print, "support_chamber_temp_display", full, supportsTemperatureDisplay);
        supportsTemperatureEdit = MergeBoolean(print, "support_chamber_temp_edit", full, supportsTemperatureEdit);

        JsonElement airduct = default;
        if (print.TryGetProperty("device", out var device) && device.ValueKind == JsonValueKind.Object)
            device.TryGetProperty("airduct", out airduct);

        if (full || airduct.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
        {
            fans.Clear();
            fanRanges.Clear();
            nonFans.Clear();
            completeParts = false;
            modeId = null;
            subMode = null;
            modes = null;
            completeModes = false;
        }

        if (airduct.ValueKind == JsonValueKind.Object)
            MergeAirduct(airduct, full);
    }

    public void AddEntities(SnapshotBuilder builder, string[] sections, BambuModel? model,
        SnapshotBuilder.Node? chamberNode = null)
    {
        if (sections.Contains("fans", StringComparer.Ordinal))
        {
            foreach (var (target, fan) in ReadFans(model))
                builder.Root.AddChild(target).Add("bambu.fan", 1, fan, BambuAirductJson.Default.BambuFan);
        }

        if (!sections.Contains("chamber", StringComparer.Ordinal) || (chamberNode is null && !HasChamberEvidence(model)))
            return;

        var capabilities = ChamberCapabilities(model);
        var selectedModes = modes?.Select(mode => new BambuChamberMode(mode.Key, ModeName(mode.Key),
            ManualFanIds(mode.Value, model))).ToArray();
        (chamberNode ?? builder.Root.AddChild("chamber")).Add("bambu.chamber", 1, new BambuChamber(
            capabilities.SupportsChamber, capabilities.SupportsChamberTemperatureDisplay,
            capabilities.SupportsChamberTemperatureEdit, model?.Id == "N6" ? true : null,
            modeId, ModeName(modeId), subMode, selectedModes), BambuAirductJson.Default.BambuChamber);
    }

    private static BambuFanPosition? Position(BambuModel? model, int partId) =>
        model?.FanMappings.FirstOrDefault(row => row.PartId == partId && row.Position.HasValue)?.Position;

    private static string FanId(BambuModel? model, int id, BambuFanPosition? position) => (position, id) switch
    {
        (BambuFanPosition.Left, _) => "fans/left",
        (BambuFanPosition.Right, _) => "fans/right",
        (_, 1) => "fans/part",
        (_, 3) when model?.Id == "N6" => "fans/exhaust",
        _ => "fans/" + id.ToString(CultureInfo.InvariantCulture),
    };

    private static string? ModeName(int? id) => id switch
    {
        0 => "cooling",
        1 => "heating",
        2 => "exhaust",
        3 => "fullCooling",
        _ => null,
    };

    private static int? Integer(JsonElement field) =>
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int value) ? value : null;

    private static int? FanSpeed(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out long packed)
            || packed is < int.MinValue or > uint.MaxValue)
            return null;

        int percent = (int)(packed & 0xff);
        return percent <= 100 ? percent : null;
    }

    private static (int Minimum, int Maximum)? ParseFanRange(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetUInt32(out uint packed))
            return null;
        // Studio packs the start and end of the range into the low and
        // high 16 bits. Offer only whole 10% steps inside that interval.
        int minimum = ((int)(packed & 0xffff) + 9) / 10 * 10;
        int maximum = (int)(packed >> 16) / 10 * 10;
        return minimum <= maximum && packed >> 16 <= 100 ? (minimum, maximum) : null;
    }

    private static bool? MergeBoolean(JsonElement print, string name, bool full, bool? previous)
    {
        if (!print.TryGetProperty(name, out var field))
            return full ? null : previous;

        return field.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static HashSet<int>? ReadControlIds(JsonElement row, string field)
    {
        if (!row.TryGetProperty(field, out var array))
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            return null;

        var ids = new HashSet<int>();
        foreach (var item in array.EnumerateArray())
        {
            if (Integer(item) is not (>= 0 and <= 0xfff and int encoded))
                return null;
            ids.Add(encoded >> 4);
        }

        return ids;
    }

    private void MergeAirduct(JsonElement airduct, bool full)
    {
        if (airduct.TryGetProperty("modeCur", out var current))
            modeId = Integer(current) is >= 0 and not 255 and int id ? id : null;
        if (airduct.TryGetProperty("subMode", out var sub))
            subMode = Integer(sub) is >= -1 and int value ? value : null;
        if (airduct.TryGetProperty("parts", out var parts))
            MergeParts(parts, full);
        if (airduct.TryGetProperty("modeList", out var list))
            ReadModes(list);
    }

    private void InvalidateFanSpeeds()
    {
        foreach (int id in fans.Keys.ToArray())
            fans[id] = null;
        completeParts = false;
    }

    private void MergeParts(JsonElement parts, bool full)
    {
        if (parts.ValueKind != JsonValueKind.Array)
        {
            InvalidateFanSpeeds();
            return;
        }

        completeParts |= full;
        var seen = new HashSet<int>();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("id", out var field)
                || Integer(field) is not (>= 0 and int encoded))
            {
                completeParts = false;
                continue;
            }

            // Studio uses the low nibble for the part type and the next byte for its ID.
            int partType = encoded & 15;
            int id = (encoded >> 4) & 0xff;
            completeParts &= seen.Add(encoded & 0xfff) && partType is 0 or 1;
            if (partType == 0)
                MergeFan(part, id);
            else
                nonFans.Add(id);
        }
    }

    private void MergeFan(JsonElement part, int id)
    {
        fans[id] = part.TryGetProperty("state", out var state) ? FanSpeed(state) : fans.GetValueOrDefault(id);
        if (part.TryGetProperty("range", out var range))
            fanRanges[id] = ParseFanRange(range);
    }

    private void ReadModes(JsonElement list)
    {
        modes = null;
        completeModes = list.ValueKind == JsonValueKind.Array;
        if (!completeModes)
            return;

        modes = [];
        foreach (var row in list.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("modeId", out var field)
                || Integer(field) is not (>= 0 and int id))
            {
                completeModes = false;
                continue;
            }

            // Studio defaults omitted control lists to empty.
            var controls = new ModeControls(ReadControlIds(row, "ctrl"), ReadControlIds(row, "off"));
            completeModes &= modes.TryAdd(id, controls) && controls.Manual is not null && controls.Off is not null;
        }
    }

    internal IEnumerable<(string Target, BambuFan Fan)> ReadFans(BambuModel? model)
    {
        var controls = modeId is int current ? modes?.GetValueOrDefault(current) : null;
        foreach (var (id, speed) in fans)
        {
            var position = Position(model, id);
            bool? forcedOff = controls?.Off?.Contains(id);
            bool? manual = forcedOff switch
            {
                true => false,
                false => controls?.Manual?.Contains(id),
                null => null,
            };
            yield return (FanId(model, id, position), new BambuFan(
                id, position?.ToString().ToLowerInvariant(), Purpose(model, id), speed, "%", manual, forcedOff));
        }
    }

    private string? Purpose(BambuModel? model, int id)
    {
        var mapping = model?.FanMappings.FirstOrDefault(row => row.PartId == id
            && (row.Mode == modeId || row.Mode == -1) && (row.SubMode is null || row.SubMode == subMode));
        return mapping?.Purpose.ToString().ToLowerInvariant() ?? id switch
        {
            1 => "part",
            3 when model?.Id == "N6" => "exhaust",
            _ => null,
        };
    }

    private string[]? ManualFanIds(ModeControls mode, BambuModel? model) => mode is { Manual: { } manual, Off: { } off }
        ? manual.Where(id => !off.Contains(id) && (!nonFans.Contains(id) || fans.ContainsKey(id)))
            .Order().Select(id => FanId(model, id, Position(model, id))).ToArray()
        : null;

    private sealed record ModeControls(HashSet<int>? Manual, HashSet<int>? Off);
}

internal sealed record BambuFan(int PartId, string? Position, string? Purpose, int? SpeedPercent, string Unit,
    bool? ManualControl, bool? ForcedOff);

internal sealed record BambuChamber(bool? HasChamber, bool? SupportsTemperatureDisplay, bool? SupportsTemperatureEdit,
    bool? SupportsActiveHeating, int? ModeId, string? Mode, int? SubMode, BambuChamberMode[]? Modes);

internal sealed record BambuChamberMode(int ModeId, string? Mode, string[]? ManualFanIds);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BambuFan))]
[JsonSerializable(typeof(BambuChamber))]
internal sealed partial class BambuAirductJson : JsonSerializerContext;
