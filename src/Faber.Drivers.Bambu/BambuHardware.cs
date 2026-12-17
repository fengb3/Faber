using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

// One MQTT connection, from the latest pushall baseline onward. A delta can contain a
// single list member, so updates are keyed by the printer's IDs, never array offsets.
internal sealed class BambuHardware
{
    private sealed class Unit
    {
        public ulong? Info;
        public bool HasTrayList;
        public readonly Dictionary<int, string?> Colors = [];
        public readonly SortedDictionary<int, string?> Materials = [];
    }

    private sealed class Extruder
    {
        public int? Nozzle;
        public BambuTemperature Temperature;
        public bool? Installed;
        public bool NozzleUnavailable => Installed == false;
    }

    private readonly SortedDictionary<int, Unit> units = [];
    private readonly SortedDictionary<int, Extruder> extruders = [];
    private readonly SortedDictionary<int, BambuNozzle> nozzles = [];
    private ulong? amsMask;
    private ulong? occupiedMask;
    private int? nozzleMask;
    private bool fullUnits, fullNozzles, seenAms, seenNozzles, seenExtruderTemperature;
    private bool invalidExtruderList;
    private BambuTemperature? bed;
    private BambuTemperature? chamber;

    public string FeederCoverage => Coverage(fullUnits && HasAllUnits() && AllReportedSlotsAccountedFor(), seenAms);

    public string ToolheadCoverage => Coverage(fullNozzles && nozzleMask is >= 0 and < 65536 &&
        Enumerable.Range(0, 16).All(i => (nozzleMask.Value & 1 << i) == 0 || nozzles.ContainsKey(i)), seenNozzles);

    public bool HasChamberTemperature => chamber.HasValue;
    internal BambuTemperature? Chamber => chamber;
    internal BambuTemperature? Bed => bed;

    // An omitted limit leaves the driver limits in force. An explicitly
    // malformed range (null) must not silently enable those wider limits.
    internal (int Minimum, int Maximum)? BedRange { get; private set; } = (0, int.MaxValue);
    internal (int Minimum, int Maximum)? NozzleRange { get; private set; } = (0, int.MaxValue);
    internal (int Minimum, int Maximum)? ChamberRange { get; private set; } = (0, int.MaxValue);

    public bool HasTemperatureEvidence =>
        bed.HasValue || HasChamberTemperature || seenExtruderTemperature || MountedNozzles().Any();

    public string TemperatureCoverage =>
        bed is { IsComplete: true } && (chamber is null or { IsComplete: true })
        && ToolheadCoverage == "complete" && MountedNozzles().All(id => NozzleTemperature(id).IsComplete)
            ? "complete" : "partial";

    private static string Coverage(bool complete, bool seen)
    {
        if (complete)
            return "complete";
        return seen ? "partial" : "unsupported";
    }

    public void Merge(JsonElement print, bool full)
    {
        if (TryObject(print, "ams", out var ams))
            MergeAms(ams, full);
        BedRange = ReadRange(print, "bed_temp_range", BedRange);
        NozzleRange = ReadRange(print, "nozzle_temp_range", NozzleRange);
        ChamberRange = ReadRange(print, "support_chamber_temp_edit_range", ChamberRange);
        bed = MergeLegacyTemperature(print, "bed_temper", "bed_target_temper", bed);
        chamber = MergeLegacyTemperature(print, "chamber_temper", "ctt", chamber);
        if (!TryObject(print, "device", out var device))
            return;

        // A component temperature supersedes both legacy fields reported in this frame.
        if (device.TryGetProperty("bed_temp", out var bedTemp))
            bed = DecodeTemperature(bedTemp);
        if (device.TryGetProperty("ctc", out var ctc))
        {
            if (HasInvalidInfo(ctc, JsonValueKind.Object, out var info))
                chamber = default(BambuTemperature);
            else if (info.ValueKind == JsonValueKind.Object && info.TryGetProperty("temp", out var chamberTemp))
                chamber = DecodeTemperature(chamberTemp);
        }

        MergeToolheads(device, full);
    }

    private static (int Minimum, int Maximum)? ReadRange(JsonElement print, string name, (int, int)? previous)
    {
        if (!print.TryGetProperty(name, out var range))
            return previous;
        if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2
            || range[0].ValueKind != JsonValueKind.Number || !range[0].TryGetInt32(out int minimum)
            || range[1].ValueKind != JsonValueKind.Number || !range[1].TryGetInt32(out int maximum)
            || minimum > maximum || maximum < 0)
            return null;

        return (Math.Max(0, minimum), maximum);
    }

    private void MergeToolheads(JsonElement device, bool full)
    {
        // Discard old evidence before merging fresh specs, even on a simultaneous swap.
        JsonElement tools = default;
        if (device.TryGetProperty("extruder", out var extruder))
        {
            if (HasInvalidInfo(extruder, JsonValueKind.Array, out tools))
            {
                foreach (int id in nozzles.Keys.ToArray())
                    nozzles[id] = new BambuNozzle();
                extruders.Clear();
            }
            else if (tools.ValueKind == JsonValueKind.Array)
                ForgetChangedBindings(tools);
        }
        if (device.TryGetProperty("nozzle", out var nozzle))
            MergeNozzles(nozzle, full);
        if (tools.ValueKind == JsonValueKind.Array)
            MergeExtruders(tools);

        if (nozzle.ValueKind == JsonValueKind.Object && nozzle.TryGetProperty("exist", out var exist))
        {
            nozzleMask = ParseNumber(exist);
            if (nozzleMask is >= 0 and < 65536 and int mask)
                ForgetAbsentNozzleBindings(mask);
        }
    }

    private void ForgetChangedBindings(JsonElement tools)
    {
        foreach (var item in tools.EnumerateArray())
        {
            if (Id(item) is not int id) continue;
            // A newly reported row has no previous binding. Its target may
            // still have old inventory data from before the row was seen.
            var tool = extruders.GetValueOrDefault(id);
            var previous = tool?.Nozzle;
            // hnow can change to 255 or null before the hotend removal bit arrives.
            var next = ReadNumber(item, "hnow", previous);
            if (next == previous) continue;
            ForgetSpec(previous);
            ForgetSpec(next);
            if (tool?.Installed == true) tool.Installed = null;
        }
    }

    private void ForgetSpec(int? nozzle)
    {
        if (nozzle is int id && nozzles.ContainsKey(id))
            nozzles[id] = new BambuNozzle();
    }

    private static bool HasInvalidInfo(JsonElement component, JsonValueKind expected, out JsonElement info)
    {
        info = default;
        return component.ValueKind != JsonValueKind.Object ||
            (component.TryGetProperty("info", out info) && info.ValueKind != expected);
    }

    private void ForgetAbsentNozzleBindings(int mask)
    {
        foreach (int id in nozzles.Keys.Where(id => id < 16 && (mask & 1 << id) == 0).ToArray())
            nozzles[id] = new BambuNozzle();
        foreach (var tool in extruders.Values)
        {
            if (tool.Nozzle is >= 0 and < 16 and int id && (mask & 1 << id) == 0)
            {
                tool.Nozzle = null;
                tool.Installed = null;
                tool.Temperature = default;
            }
        }
    }

    private void MergeNozzles(JsonElement nozzle, bool full)
    {
        seenNozzles = true;
        if (HasInvalidInfo(nozzle, JsonValueKind.Array, out var list))
        {
            fullNozzles = false;
            nozzles.Clear();
            extruders.Clear();
            if (nozzle.ValueKind != JsonValueKind.Object)
                nozzleMask = null;
            return;
        }
        if (list.ValueKind == JsonValueKind.Undefined)
            return;

        var seen = new HashSet<int>();
        bool parsed = true;
        foreach (var item in list.EnumerateArray())
        {
            if (Id(item) is not int id || !seen.Add(id))
            {
                parsed = false;
                continue;
            }
            var previous = nozzles.GetValueOrDefault(id) ?? new BambuNozzle();
            nozzles[id] = previous.Merge(item);
        }
        if (full || !parsed)
            fullNozzles = full && parsed;
    }

    private void MergeExtruders(JsonElement tools)
    {
        var seen = new HashSet<int>();
        foreach (var item in tools.EnumerateArray())
        {
            if (Id(item) is not int id || !seen.Add(id))
            {
                invalidExtruderList = true;
                continue;
            }
            if (!extruders.TryGetValue(id, out var tool))
                extruders[id] = tool = new();
            var previous = tool.Nozzle;
            tool.Nozzle = ReadNumber(item, "hnow", previous);
            if (tool.Nozzle != previous)
                tool.Temperature = default;
            if (item.TryGetProperty("info", out var info))
                UpdatePresence(tool, info);

            if (item.TryGetProperty("temp", out var temperature))
            {
                seenExtruderTemperature = true;
                tool.Temperature = DecodeTemperature(temperature);
            }
        }
    }

    private void UpdatePresence(Extruder tool, JsonElement info)
    {
        tool.Installed = info.ValueKind == JsonValueKind.Number && info.TryGetUInt32(out uint flags) && (flags & 8) != 0;
        // The previous nozzle may already have a new owner and fresh specs.
        if (tool.NozzleUnavailable) ForgetSpec(tool.Nozzle);
    }

    internal bool NozzleUnavailable(int id) => BoundExtruder(id)?.Value.NozzleUnavailable == true;

    private void MergeAms(JsonElement ams, bool full)
    {
        seenAms = true;
        amsMask = ReadHex(ams, "ams_exist_bits", amsMask);
        ulong? newOccupied = ReadHex(ams, "tray_exist_bits", occupiedMask);
        if (newOccupied != occupiedMask)
        {
            foreach (var (id, unit) in units)
            foreach (var slot in unit.Materials.Keys.ToArray())
            {
                var bit = SlotIndex(id, slot, unit.Info);
                if (bit.HasValue && Bit(occupiedMask, bit.Value) != Bit(newOccupied, bit.Value))
                {
                    unit.Materials[slot] = null;
                    unit.Colors.Remove(slot);
                }
            }
        }
        occupiedMask = newOccupied;

        if (TryArray(ams, "ams", out var array))
            MergeUnits(array, full);

        // Firmware may repeat a disconnected unit's list entry. Reconcile after the
        // delta so that even an abbreviated row can use the unit's cached model.
        if (amsMask is ulong connected)
            foreach (var (id, unit) in units.ToArray())
                if (UnitIndex(id, unit.Info) is int bit && Bit(connected, bit) == false)
                    units.Remove(id);
    }

    private void MergeUnits(JsonElement array, bool full)
    {
        bool valid = true;
        foreach (var item in array.EnumerateArray())
        {
            if (Id(item) is not int id)
            {
                valid = false;
                continue;
            }
            if (!units.TryGetValue(id, out var unit))
                units[id] = unit = new();
            unit.Info = ReadHex(item, "info", unit.Info);
            if (TryArray(item, "tray", out var trays))
                MergeTrays(unit, trays, full);
        }
        if (full || !valid)
            fullUnits = full && valid;
    }

    private static void MergeTrays(Unit unit, JsonElement trays, bool full)
    {
        bool validSlots = true;
        foreach (var tray in trays.EnumerateArray())
        {
            if (Id(tray) is not int slot)
            {
                validSlots = false;
                continue;
            }
            MergeTray(unit, slot, tray);
        }
        if (full || !validSlots)
            unit.HasTrayList = full && validSlots && unit.Materials.Count > 0;
    }

    private static void MergeTray(Unit unit, int slot, JsonElement tray)
    {
        unit.Materials.TryAdd(slot, null);
        if (tray.TryGetProperty("tray_type", out var material))
        {
            string? name = material.ValueKind == JsonValueKind.String ? material.GetString() : null;
            if (unit.Materials[slot] != name) unit.Colors.Remove(slot);
            unit.Materials[slot] = string.IsNullOrWhiteSpace(name) ? null : name;
        }
        if (tray.TryGetProperty("tray_color", out var color))
            unit.Colors[slot] = color.ValueKind == JsonValueKind.String ? color.GetString() : null;
    }

    public SnapshotBuilder.Node? AddEntities(SnapshotBuilder snapshot, string[] sections)
    {
        bool includeToolheads = sections.Contains("toolheads", StringComparer.Ordinal);
        bool includeTemperatures = sections.Contains("temperatures", StringComparer.Ordinal);
        Dictionary<int, SnapshotBuilder.Node> mounted = [];
        if (includeToolheads || includeTemperatures)
            AddNozzles(snapshot, mounted, includeToolheads, includeTemperatures);

        if (includeTemperatures && bed is { } bedReading)
            AddTemperature(snapshot.Root.AddChild("bed"), bedReading);

        SnapshotBuilder.Node? chamberNode = null;
        if (chamber is { } chamberReading && (includeTemperatures || sections.Contains("chamber", StringComparer.Ordinal)))
        {
            chamberNode = snapshot.Root.AddChild("chamber");
            AddTemperature(chamberNode, chamberReading);
        }

        if (sections.Contains("feeders", StringComparer.Ordinal))
            AddFeeders(snapshot, mounted);

        return chamberNode;
    }

    private void AddNozzles(SnapshotBuilder snapshot, Dictionary<int, SnapshotBuilder.Node> mounted,
        bool includeToolheads, bool includeTemperatures)
    {
        SnapshotBuilder.Node? head = null;
        foreach (int id in MountedNozzles())
        {
            head ??= snapshot.Root.AddChild("head-0", FaberComponents.Toolhead);
            var node = mounted[id] = head.AddChild($"nozzle-{id}", FaberComponents.Nozzle);
            if (includeToolheads)
            {
                var spec = nozzles[id] with { ExtruderId = GetExtruderIndex(node.Id) };
                node.Add("bambu.nozzle", 1, spec, BambuNozzleJson.Default.BambuNozzle);
            }
            var temperature = NozzleTemperature(id);
            if (includeToolheads && temperature.Celsius is double value)
                node.Add(FaberComponents.Temperature, new Temperature(value));
            if (includeTemperatures)
                AddTemperature(node, temperature);
        }
    }

    // Studio's nozzle ID high nibble marks rack nozzles. Only enumerate
    // explicitly present head-mounted nozzles. Rack topology is not mapped.
    internal IEnumerable<int> MountedNozzles() =>
        nozzles.Keys.Where(id => id < 16 && nozzleMask is >= 0 && (nozzleMask & 1 << id) != 0);

    internal BambuNozzle? InstalledNozzle(int extruderId)
    {
        if (!extruders.TryGetValue(extruderId, out var tool) || tool.Installed != true || tool.Nozzle is not int id
            || GetExtruderIndex($"nozzle-{id}") != extruderId)
            return null;
        return nozzles[id];
    }

    internal int? GetExtruderIndex(string target)
    {
        if (invalidExtruderList || ToolheadCoverage != "complete")
            return null;

        foreach (int id in MountedNozzles())
        {
            if (target != $"nozzle-{id}" || BoundExtruder(id) is not { } binding)
                continue;

            // X2D addresses its two extruders directly. Never reinterpret a
            // rack nozzle address or an unknown tool as an extruder index.
            return binding.Key is 0 or 1 && !binding.Value.NozzleUnavailable ? binding.Key : null;
        }

        return null;
    }

    internal BambuTemperature NozzleTemperature(int id) => BoundExtruder(id)?.Value.Temperature ?? default;

    private KeyValuePair<int, Extruder>? BoundExtruder(int id)
    {
        KeyValuePair<int, Extruder>? bound = null;
        foreach (var tool in extruders)
        {
            if (tool.Value.Nozzle != id)
                continue;
            if (bound is not null)
                return null;
            bound = tool;
        }

        return bound;
    }

    private static void AddTemperature(SnapshotBuilder.Node node, BambuTemperature value) =>
        node.Add("bambu.temperature", 1, value, BambuTemperatureJson.Default.BambuTemperature);

    private void AddFeeders(SnapshotBuilder snapshot, Dictionary<int, SnapshotBuilder.Node> mounted)
    {
        foreach (var (id, unit) in units)
        {
            var feeder = snapshot.Root.AddChild($"ams-{id}", FaberComponents.Feeder);
            foreach (var (slot, material) in unit.Materials)
            {
                int? bit = SlotIndex(id, slot, unit.Info);
                bool? occupied = bit.HasValue ? Bit(occupiedMask, bit.Value) : null;
                feeder.AddChild($"ams-{id}/slot-{slot}", FaberComponents.Slot,
                    new FilamentSlot(occupied, occupied == false ? null : material, occupied == false ? null : unit.Colors.GetValueOrDefault(slot)));
            }
            // Successive hops are directly observed: AMS binding -> extruder -> mounted nozzle.
            // 0xE is an indirect binding (switch/rack); never guess its wiring.
            if (unit.Info is ulong info)
            {
                int extruderId = (int)((info >> 8) & 15);
                if (extruderId < 14 && extruders.TryGetValue(extruderId, out var tool) &&
                    tool.Nozzle is int nozzle && mounted.TryGetValue(nozzle, out var to))
                    feeder.ConnectTo(to, "feeds");
            }
        }
    }

    private bool AllReportedSlotsAccountedFor()
    {
        ulong listed = 0;
        foreach (var (id, unit) in units)
        {
            if (!unit.HasTrayList)
                return false;
            foreach (int slot in unit.Materials.Keys)
            {
                if (SlotIndex(id, slot, unit.Info) is not int index)
                    return false;
                listed |= 1UL << index;
            }
        }
        return occupiedMask is not ulong occupied || (occupied & ~listed) == 0;
    }

    private bool HasAllUnits()
    {
        ulong listed = 0;
        foreach (var (id, unit) in units)
        {
            if (UnitIndex(id, unit.Info) is not int bit)
                return false;
            listed |= 1UL << bit;
        }
        return amsMask is ulong mask ? mask == listed : units.Count > 0;
    }

    private static int? UnitIndex(int id, ulong? info)
    {
        // Fleet Hub §§4.1.4 and 5.3 assign AMS/Pro and AMS HT separate ID ranges.
        // Older reports may omit the type. An explicit conflicting type is unknown.
        return (id, info & 15) switch
        {
            (< 4, null or 1 or 2 or 3) => id,
            (>= 128 and <= 135, null or 4) => 4 + id - 128,
            _ => null,
        };
    }

    private static int? SlotIndex(int unit, int slot, ulong? info)
    {
        // The first four units have four tray bits each, followed by one per AMS HT.
        return UnitIndex(unit, info) switch
        {
            >= 0 and < 4 when slot < 4 => unit * 4 + slot,
            >= 4 and <= 11 when slot == 0 => 16 + unit - 128,
            _ => null,
        };
    }

    private static bool? Bit(ulong? mask, int bit) => mask is ulong value ? (value & 1UL << bit) != 0 : null;

    private static int? Id(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        ReadNumber(item, "id", null) is >= 0 and <= 255 and int id ? id : null;

    private static int? ReadNumber(JsonElement obj, string key, int? previous) =>
        obj.TryGetProperty(key, out var value) ? ParseNumber(value) : previous;

    private static int? ParseNumber(JsonElement value) =>
        int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
        && parsed >= 0 ? parsed : null;

    private static BambuTemperature? MergeLegacyTemperature(JsonElement obj, string measuredKey, string targetKey,
        BambuTemperature? previous)
    {
        bool hasMeasured = obj.TryGetProperty(measuredKey, out var measured);
        bool hasTarget = obj.TryGetProperty(targetKey, out var target);
        if (!hasMeasured && !hasTarget)
            return previous;

        return new(
            hasMeasured ? ParseTemperature(measured) : previous?.Celsius,
            hasTarget ? ParseTemperature(target) : previous?.TargetCelsius);
    }

    internal static double? ParseTemperature(JsonElement field) =>
        double.TryParse(field.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) ? value : null;

    private static BambuTemperature DecodeTemperature(JsonElement value)
    {
        // Firmware may encode the same 32 bits as a signed or unsigned integer.
        if (!long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long packed)
            || packed is < int.MinValue or > uint.MaxValue)
            return default;

        uint bits = unchecked((uint)packed);
        return new(DecodeHalf(bits & 0xffff), DecodeHalf(bits >> 16));
    }

    private static double? DecodeHalf(uint bits) => bits == 0xffff ? null : bits;

    private static ulong? ReadHex(JsonElement obj, string key, ulong? previous)
    {
        if (!obj.TryGetProperty(key, out var value))
            return previous;
        return value.ValueKind == JsonValueKind.String && ulong.TryParse(value.GetString(), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out ulong parsed) ? parsed : null;
    }

    private static bool TryObject(JsonElement obj, string name, out JsonElement property) =>
        obj.TryGetProperty(name, out property) && property.ValueKind == JsonValueKind.Object;
    private static bool TryArray(JsonElement obj, string name, out JsonElement property) =>
        obj.TryGetProperty(name, out property) && property.ValueKind == JsonValueKind.Array;
}

[StructLayout(LayoutKind.Auto)]
internal readonly record struct BambuTemperature(double? Celsius, double? TargetCelsius)
{
    [JsonIgnore]
    public bool IsComplete => Celsius.HasValue && TargetCelsius.HasValue;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BambuTemperature))]
internal sealed partial class BambuTemperatureJson : JsonSerializerContext;
