using System.Globalization;
using System.Text.Json;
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
        public readonly SortedDictionary<int, string?> Materials = [];
    }

    private sealed class Extruder
    {
        public int? Nozzle;
        public int? PackedTemperature;
    }

    private readonly SortedDictionary<int, Unit> units = [];
    private readonly SortedDictionary<int, Extruder> extruders = [];
    private readonly SortedSet<int> nozzles = [];
    private ulong? amsMask;
    private ulong? occupiedMask;
    private int? nozzleMask;
    private bool fullUnits, fullNozzles, seenAms, seenNozzles;

    public string FeederCoverage => fullUnits && HasAllUnits() && AllReportedSlotsAccountedFor()
        ? "complete" : seenAms ? "partial" : "unsupported";

    public string ToolheadCoverage => fullNozzles && nozzleMask is >= 0 and < 65536 &&
        Enumerable.Range(0, 16).All(i => (nozzleMask.Value & 1 << i) == 0 || nozzles.Contains(i))
        ? "complete" : seenNozzles ? "partial" : "unsupported";

    public void Merge(JsonElement print, bool full)
    {
        if (TryObject(print, "ams", out var ams))
            MergeAms(ams, full);
        if (!TryObject(print, "device", out var device))
            return;
        if (TryObject(device, "nozzle", out var nozzle))
        {
            seenNozzles = true;
            nozzleMask = ReadNumber(nozzle, "exist", nozzleMask);
            if (TryArray(nozzle, "info", out var list))
            {
                bool parsed = true;
                foreach (var item in list.EnumerateArray())
                {
                    if (Id(item) is int id)
                        nozzles.Add(id);
                    else
                        parsed = false;
                }
                if (full || !parsed)
                    fullNozzles = full && parsed;
            }
        }

        if (TryObject(device, "extruder", out var extruder) && TryArray(extruder, "info", out var tools))
            foreach (var item in tools.EnumerateArray())
            {
                if (Id(item) is not int id)
                    continue;
                if (!extruders.TryGetValue(id, out var tool))
                    extruders[id] = tool = new();
                tool.Nozzle = ReadNumber(item, "hnow", tool.Nozzle);
                tool.PackedTemperature = ReadNumber(item, "temp", tool.PackedTemperature);
            }
    }

    private void MergeAms(JsonElement ams, bool full)
    {
        seenAms = true;
        amsMask = ReadHex(ams, "ams_exist_bits", amsMask);
        if (amsMask is ulong connected)
            foreach (int id in units.Keys.Where(id => id < 4 && (connected & 1UL << id) == 0).ToArray())
                units.Remove(id);
        ulong? newOccupied = ReadHex(ams, "tray_exist_bits", occupiedMask);
        if (newOccupied != occupiedMask)
        {
            foreach (var (id, unit) in units)
            foreach (var slot in unit.Materials.Keys.ToArray())
            {
                var bit = SlotIndex(id, slot, unit.Info);
                if (bit.HasValue && Bit(occupiedMask, bit.Value) != Bit(newOccupied, bit.Value))
                    unit.Materials[slot] = null;
            }
        }
        occupiedMask = newOccupied;

        if (!TryArray(ams, "ams", out var array))
            return;
        bool valid = true;
        foreach (var item in array.EnumerateArray())
        {
            if (Id(item) is not int id) { valid = false; continue; }
            if (id < 4 && Bit(amsMask, id) == false)
                continue;
            if (!units.TryGetValue(id, out var unit))
                units[id] = unit = new();
            unit.Info = ReadHex(item, "info", unit.Info);
            if (!TryArray(item, "tray", out var trays))
                continue;
            bool validSlots = true;
            foreach (var tray in trays.EnumerateArray())
            {
                if (Id(tray) is not int slot) { validSlots = false; continue; }
                unit.Materials.TryAdd(slot, null);
                if (tray.TryGetProperty("tray_type", out var material))
                    unit.Materials[slot] = material.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(material.GetString()) ? material.GetString() : null;
            }
            if (full || !validSlots)
                unit.HasTrayList = full && validSlots && unit.Materials.Count > 0;
        }
        if (full || !valid)
            fullUnits = full && valid;
    }

    public void AddEntities(SnapshotBuilder snapshot, string[] sections)
    {
        Dictionary<int, SnapshotBuilder.Node> mounted = [];
        if (sections.Contains("toolheads", StringComparer.Ordinal))
        {
            // Studio's nozzle ID high nibble marks rack nozzles. Only enumerate
            // explicitly present head-mounted nozzles. Rack topology is not mapped.
            SnapshotBuilder.Node? head = null;
            foreach (int id in nozzles.Where(id => id < 16 && nozzleMask is >= 0 && (nozzleMask & 1 << id) != 0))
            {
                head ??= snapshot.Root.AddChild("head-0", FaberComponents.Toolhead);
                var node = mounted[id] = head.AddChild($"nozzle-{id}", FaberComponents.Nozzle);
                var tools = extruders.Values.Where(t => t.Nozzle == id).ToArray();
                if (tools.Length == 1 && tools[0].PackedTemperature is int temp && (temp & 0xffff) != 0xffff)
                    node.Add(FaberComponents.Temperature, new Temperature(temp & 0xffff));
            }
        }
        if (!sections.Contains("feeders", StringComparer.Ordinal))
            return;
        foreach (var (id, unit) in units)
        {
            var feeder = snapshot.Root.AddChild($"ams-{id}", FaberComponents.Feeder);
            foreach (var (slot, material) in unit.Materials)
            {
                int? bit = SlotIndex(id, slot, unit.Info);
                bool? occupied = bit.HasValue ? Bit(occupiedMask, bit.Value) : null;
                feeder.AddChild($"ams-{id}/slot-{slot}", FaberComponents.Slot,
                    new FilamentSlot(occupied, occupied == false ? null : material));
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
                if (SlotIndex(id, slot, unit.Info) is int index)
                    listed |= 1UL << index;
        }
        return occupiedMask is not ulong occupied || (occupied & ~listed) == 0;
    }

    private bool HasAllUnits()
    {
        if (amsMask is not ulong mask)
            return units.Count > 0;
        for (int i = 0; i < 4; i++)
            if (Bit(mask, i) == true && !units.ContainsKey(i))
                return false;
        // Extended masks have model-specific assignments. Only claim a complete
        // inventory when we can reconcile all bits with observed identifiers.
        return (mask >> 4) == 0;
    }

    private static int? SlotIndex(int unit, int slot, ulong? info)
    {
        // Bambu Studio DevAms.GetTrayId. Unknown models keep slot occupancy unknown.
        int? type = info is ulong raw ? (int)(raw & 15) : null;
        if (unit < 4 && slot < 4 && type is null or 1 or 2 or 3)
            return unit * 4 + slot;
        if (type == 4 && unit is >= 128 and <= 135 && slot == 0)
            return 16 + unit - 128;
        return null;
    }

    private static bool? Bit(ulong? mask, int bit) => mask is ulong value ? (value & 1UL << bit) != 0 : null;

    private static int? Id(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        ReadNumber(item, "id", null) is >= 0 and <= 255 and int id ? id : null;

    private static int? ReadNumber(JsonElement obj, string key, int? previous) =>
        !obj.TryGetProperty(key, out var value) ? previous :
            int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0 ? parsed : null;

    private static ulong? ReadHex(JsonElement obj, string key, ulong? previous) =>
        !obj.TryGetProperty(key, out var value) ? previous :
            value.ValueKind == JsonValueKind.String && ulong.TryParse(value.GetString(), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out ulong parsed) ? parsed : null;

    private static bool TryObject(JsonElement obj, string name, out JsonElement property) =>
        obj.TryGetProperty(name, out property) && property.ValueKind == JsonValueKind.Object;
    private static bool TryArray(JsonElement obj, string name, out JsonElement property) =>
        obj.TryGetProperty(name, out property) && property.ValueKind == JsonValueKind.Array;
}
