using System.Globalization;
using System.Xml.Linq;

namespace Faber.Drivers.Bambu;

internal sealed record SliceNozzle(int Extruder, decimal Diameter, string Flow);

internal sealed partial record BambuSlice
{
    internal SliceNozzle[] Nozzles { get; init; } = [];

    internal void RequireMatchingNozzles(BambuHardware hardware)
    {
        if (Nozzles.Length == 0)
            throw new InvalidOperationException("切片喷嘴口径、流量档或挤出机映射缺失或冲突，无法核实。请重新切片。");
        foreach (var required in Nozzles)
        {
            var actual = hardware.InstalledNozzle(required.Extruder);
            string expected = string.Create(CultureInfo.InvariantCulture, $"挤出机 {required.Extruder} 切片要求 {required.Diameter:0.###} mm、{required.Flow}");
            if (actual?.DiameterMm is not decimal diameter || actual.FlowType is not string flow)
                throw new InvalidOperationException($"{expected}，实机喷嘴规格或绑定未知或冲突。请核对 toolheads 与机身设置。");
            if (required.Diameter != diameter || required.Flow != flow)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                    $"{expected}，实机报告 {diameter:0.###} mm、{flow}，喷嘴配置不匹配。请核对机身并重新切片。"));
        }
    }

    // Studio uses one-based filament_map / XML extruder_id, zero-based group IDs,
    // and a separate logical-to-physical permutation. Never use group IDs as MQTT IDs.
    private static SliceNozzle[] ReadNozzles(Dictionary<string, string> fields, SliceFilament[] filaments, XElement? plate)
    {
        var physical = FieldList(fields, "physical_extruder_map");
        if (physical is not (["1", "0"] or ["0", "1"])) return [];
        var tools = FieldList(fields, "filament_map");
        var groups = FieldList(fields, "filament_nozzle_map");
        var diameters = FieldList(fields, "nozzle_diameter");
        var flows = FieldList(fields, "nozzle_volume_type");
        Dictionary<string, SliceNozzle> used = new(StringComparer.Ordinal);
        foreach (int id in filaments.Select(f => f.Id))
        {
            int index = id - 1;
            int logical = tools.ElementAtOrDefault(index) switch { "1" => 0, "2" => 1, _ => -1 };
            if (logical < 0) return [];
            var group = groups.ElementAtOrDefault(index);
            var diameter = BambuNozzle.ParseDiameter(diameters.ElementAtOrDefault(logical));
            var flow = FlowName(flows.ElementAtOrDefault(logical));
            if (diameter is null || flow is null || group is not ("0" or "1")) return [];
            var required = new SliceNozzle(int.Parse(physical[logical], CultureInfo.InvariantCulture), diameter.Value, flow);
            if (used.GetValueOrDefault(group, required) != required) return [];
            if (!MatchesPlate(plate, id, group, logical, required)) return [];
            used[group] = required;
        }
        return VerifyGroups(fields, physical, used, plate);
    }

    private static SliceNozzle[] VerifyGroups(Dictionary<string, string> fields, string[] physical,
        Dictionary<string, SliceNozzle> used, XElement? plate)
    {
        // MatchesPlate requires exactly one declaration per used group. Studio
        // only emits used groups, so any additional declaration is a conflict.
        if (plate is not null && plate.Elements("nozzle").Count() != used.Count) return [];
        if (used.Values.Select(n => n.Extruder).Distinct().Count() != used.Count) return [];
        foreach (var required in used.Values)
        {
            int logical = Array.IndexOf(physical, required.Extruder.ToString(CultureInfo.InvariantCulture));
            if (!Consistent(fields, logical, required)) return [];
        }
        return used.Values.ToArray();
    }

    private static bool Consistent(Dictionary<string, string> fields, int logical, SliceNozzle required)
    {
        if (fields.ContainsKey("extruder_nozzle_diameter") &&
            BambuNozzle.ParseDiameter(FieldList(fields, "extruder_nozzle_diameter").ElementAtOrDefault(logical)) != required.Diameter)
            return false;
        return !fields.ContainsKey("extruder_nozzle_volume_type")
            || FlowName(FieldList(fields, "extruder_nozzle_volume_type").ElementAtOrDefault(logical)) == required.Flow;
    }

    private static bool MatchesPlate(XElement? plate, int filamentId, string group, int logical, SliceNozzle required)
    {
        if (plate is null) return true;
        if (!MatchesFilamentMap(plate, filamentId, logical)) return false;
        var filament = plate.Elements("filament").SingleOrDefault(f =>
            (string?)f.Attribute("id") == filamentId.ToString(CultureInfo.InvariantCulture));
        var nozzles = plate.Elements("nozzle").Where(n => (string?)n.Attribute("id") == group).ToArray();
        if (filament is null || (string?)filament.Attribute("group_id") != group || nozzles.Length != 1
            || (string?)nozzles[0].Attribute("extruder_id") != (logical + 1).ToString(CultureInfo.InvariantCulture)) return false;
        if (!MatchesSettings(filament, required) || !MatchesSettings(nozzles[0], required)) return false;

        var diameters = Meta(plate, "nozzle_diameters")?.Split(',', StringSplitOptions.TrimEntries);
        var flows = Meta(plate, "nozzle_volume_type")?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        return (diameters is null || BambuNozzle.ParseDiameter(diameters.ElementAtOrDefault(logical)) == required.Diameter)
            && (flows is null || FlowName(flows.ElementAtOrDefault(logical)) == required.Flow);
    }

    private static bool MatchesFilamentMap(XElement plate, int filamentId, int logical)
    {
        var maps = plate.Elements("metadata").Where(m => (string?)m.Attribute("key") == "filament_maps").ToArray();
        if (maps.Length == 0) return true;
        if (maps.Length != 1 || (string?)maps[0].Attribute("value") is not string value) return false;
        var entries = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return entries.ElementAtOrDefault(filamentId - 1) == (logical + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static bool MatchesSettings(XElement element, SliceNozzle required) =>
        BambuNozzle.ParseDiameter((string?)element.Attribute("nozzle_diameter")) == required.Diameter
        && FlowName((string?)element.Attribute("volume_type")) == required.Flow;

    private static string? FlowName(string? value) => value switch
    {
        "0" or "Standard" => "Standard",
        "1" or "High Flow" => "High Flow",
        "5" or "E3D High Flow" => "E3D High Flow",
        _ => null,
    };
}
