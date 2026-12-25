using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed record SliceFilament(int Id, string? Material, string? Color);
internal sealed partial record BambuSlice(int Plate, SliceFilament[] Filaments)
{
    internal static BambuSlice Read(StorageRequest request, int? selected)
    {
        using var input = File.OpenRead(request.Source);
        if (request.Name.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase))
            return ReadPackage(input, selected);
        if (!request.Name.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) || selected is not (null or 1))
            throw new InvalidOperationException("裸 G-code 只有一盘。请确认文件类型和盘号。");
        return ReadGcode(input);
    }

    internal static BambuSlice ReadPackage(Stream input, int? selected)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var plates = Plates(Member(zip, "Metadata/slice_info.config")).ToDictionary(p => PlateId(p, "index"));
        var ids = plates.Keys.ToHashSet();
        if (zip.GetEntry("Metadata/model_settings.config") is not null)
            ids.UnionWith(Plates(Member(zip, "Metadata/model_settings.config")).Select(p => PlateId(p, "plater_id")));
        int id = selected ?? (ids.Count == 1 ? ids.Single() : throw new InvalidOperationException("多盘文件需要 --plate 指定一盘。"));
        if (!plates.TryGetValue(id, out var plate)) throw new InvalidOperationException("指定盘不存在或尚未切片。");
        string gcode = string.Create(CultureInfo.InvariantCulture, $"Metadata/plate_{id}.gcode");
        if (zip.Entries.SingleOrDefault(e => e.FullName == gcode) is not { Length: > 0 } member)
            throw new InvalidOperationException("指定盘尚未切片。");
        var materials = plate.Elements("filament").Select(f => new SliceFilament(ParseId((string?)f.Attribute("id")),
            (string?)f.Attribute("type"), (string?)f.Attribute("color"))).ToArray();
        var model = Meta(plate, "printer_model_id");
        if (string.IsNullOrWhiteSpace(model))
        {
            // Bambu Studio CLI can leave the plate model blank. Require both project and selected G-code to identify X2D.
            CheckProjectModel(zip);
        }
        else
        {
            CheckModel(model);
        }

        using var data = member.Open();
        var selectedCode = ReadGcode(data, plate, string.IsNullOrWhiteSpace(model) ? null : materials);
        CheckFilaments(materials, selectedCode.Filaments);
        return selectedCode with { Plate = id, Filaments = materials };
    }

    private static void CheckFilaments(SliceFilament[] declared, SliceFilament[] used)
    {
        const string error = "所选盘的耗材清单与 G-code 不一致或无法核实。";
        if (used.Length == 0 || declared.Length != used.Length || declared.DistinctBy(f => f.Id).Count() != declared.Length)
            throw new InvalidOperationException(error);
        var byId = declared.ToDictionary(f => f.Id);

        foreach (var filament in used)
        {
            if (!byId.Remove(filament.Id, out var expected) || !Known(filament.Material) || !Known(expected.Material)
                || !string.Equals(filament.Material, expected.Material, StringComparison.OrdinalIgnoreCase)
                || Color(filament.Color) != Color(expected.Color))
                throw new InvalidOperationException(error);
        }
    }

    private static void CheckProjectModel(ZipArchive zip)
    {
        var entry = zip.Entries.SingleOrDefault(e => e.FullName == "Metadata/project_settings.config");
        if (entry is not { Length: > 0 and <= 16 * 1024 * 1024 })
            throw new InvalidOperationException("缺少有效的切片项目配置。");
        try
        {
            using var data = entry.Open();
            using var project = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = project.RootElement;
            CheckModel(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("printer_model", out var model)
                && model.ValueKind == JsonValueKind.String ? model.GetString() : null);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("切片项目配置无效。", ex);
        }
    }

    private static XElement Member(ZipArchive zip, string name)
    {
        var entry = zip.Entries.SingleOrDefault(e => e.FullName == name) ?? throw new InvalidOperationException("缺少切片元数据。");
        using var data = entry.Open();
        return Xml(data);
    }

    internal static XElement Xml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 16 * 1024 * 1024 });
        return XElement.Load(reader);
    }

    internal static IEnumerable<XElement> Plates(XElement root) => root.Elements("plate");
    internal static int PlateId(XElement plate, string key) => ParseId(Meta(plate, key));
    internal static string? Meta(XElement plate, string key) => (string?)plate.Elements("metadata")
        .SingleOrDefault(m => (string?)m.Attribute("key") == key)?.Attribute("value");

    internal static int ParseId(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
        ? value : throw new InvalidOperationException("切片包含无效的编号。");

    private static void CheckModel(string? model)
    {
        if (model is not ("N6" or "N6-V2" or "Bambu Lab X2D" or "X2D"))
            throw new InvalidOperationException("无法确认切片的目标机型为 X2D。");
    }

    internal static BambuSlice ReadGcode(Stream input) => ReadGcode(input, null, null);

    private static BambuSlice ReadGcode(Stream input, XElement? plate, SliceFilament[]? declared)
    {
        using var reader = new StreamReader(input, leaveOpen: true);
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        bool header = false;
        bool config = false;
        bool complete = false;
        while (reader.ReadLine() is { } line)
        {
            // Legacy packages can be inspected, but cannot establish a safe nozzle mapping.
            if (declared is not null && IsToolpath(line)) return new(1, declared);
            if (line == "; CONFIG_BLOCK_END") { complete = config; break; }
            if (line == "; HEADER_BLOCK_START") header = true;
            else if (line == "; HEADER_BLOCK_END") header = false;
            else if (line == "; CONFIG_BLOCK_START") config = true;
            else if (header && line.StartsWith("; filament:", StringComparison.Ordinal))
                AddField(fields, "ids", line[11..]);
            else if (config && line.StartsWith(';'))
                AddConfig(fields, line);
        }
        if (!complete) throw new InvalidOperationException("缺少完整的切片配置块。");
        RequireToolpath(reader);
        return FromFields(fields, plate);
    }

    private static BambuSlice FromFields(Dictionary<string, string> fields, XElement? plate)
    {
        if (!fields.TryGetValue("ids", out var used)) throw new InvalidOperationException("G-code 缺少可核实的切片耗材编号。");
        CheckModel(fields.GetValueOrDefault("printer_model"));
        var types = FieldList(fields, "filament_type");
        var colors = FieldList(fields, "filament_colour");
        if (plate is not null)
        {
            foreach (int index in DedicatedSupportIndices(plate, fields, types, colors.Length)) types[index] = "PLA-S";
        }
        var filaments = used.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(ParseId).Select(id => new SliceFilament(id, types.ElementAtOrDefault(id - 1), colors.ElementAtOrDefault(id - 1))).ToArray();
        return new(1, filaments) { Nozzles = ReadNozzles(fields, filaments, plate) };
    }

    // Studio can encode PLA-S as PLA plus a dedicated support flag. A filament's
    // use in a support structure says nothing about its material.
    private static List<int> DedicatedSupportIndices(XElement plate, Dictionary<string, string> fields, string[] types, int colorCount)
    {
        var flags = fields.GetValueOrDefault("filament_is_support")?.Split(',', StringSplitOptions.TrimEntries) ?? [];
        var models = fields.GetValueOrDefault("filament_ids")?.Split(';', StringSplitOptions.TrimEntries) ?? [];
        if (flags.Length != types.Length || models.Length != types.Length || colorCount != types.Length
            || flags.Any(flag => flag is not ("0" or "1")) || models.Any(string.IsNullOrEmpty)) return [];

        // Check the whole selected plate before changing any type. A conflicting
        // model or misplaced flag makes the positional lists unreliable.
        List<int> dedicated = [];
        foreach (var filament in plate.Elements("filament"))
        {
            int index = ParseId((string?)filament.Attribute("id")) - 1;
            string? model = (string?)filament.Attribute("tray_info_idx");
            if (model is not null && model != models.ElementAtOrDefault(index)) return [];
            if (types.ElementAtOrDefault(index) != "PLA") continue;
            if (flags[index] == "0" && models[index] != "GFS05") continue;
            if (flags[index] != "1" || model != "GFS05" || (string?)filament.Attribute("type") != "PLA-S") return [];
            dedicated.Add(index);
        }
        return dedicated;
    }

    private static void RequireToolpath(StreamReader reader)
    {
        while (reader.ReadLine() is { } line)
            if (IsToolpath(line)) return;
        throw new InvalidOperationException("所选盘没有可核实的切片打印路径。");
    }

    private static bool IsToolpath(ReadOnlySpan<char> line)
    {
        int comment = line.IndexOf(';');
        var instruction = (comment < 0 ? line : line[..comment]).Trim();
        bool move = instruction.StartsWith("G1 ", StringComparison.Ordinal) || instruction.StartsWith("G2 ", StringComparison.Ordinal)
            || instruction.StartsWith("G3 ", StringComparison.Ordinal);
        return move && instruction.Contains(" E", StringComparison.Ordinal)
            && (instruction.Contains(" X", StringComparison.Ordinal) || instruction.Contains(" Y", StringComparison.Ordinal));
    }

    private static void AddConfig(Dictionary<string, string> fields, string line)
    {
        int equals = line.IndexOf('=');
        var key = line[1..(equals < 0 ? line.Length : equals)].Trim();
        if (key is not ("printer_model" or "filament_type" or "filament_colour" or "filament_is_support" or "filament_ids"
            or "nozzle_diameter" or "nozzle_volume_type"
            or "physical_extruder_map" or "filament_map" or "filament_nozzle_map" or "extruder_nozzle_diameter" or "extruder_nozzle_volume_type")) return;
        if (!line.StartsWith($"; {key} = ", StringComparison.Ordinal))
        {
            if (key is "filament_is_support" or "filament_ids") throw new InvalidOperationException("切片耗材配置字段格式无效。");
            return;
        }
        AddField(fields, key, line[(equals + 1)..]);
    }

    private static void AddField(Dictionary<string, string> fields, string key, string value)
    {
        if (!fields.TryAdd(key, value.Trim())) throw new InvalidOperationException("切片配置字段重复，无法核实。");
    }

    private static string[] FieldList(Dictionary<string, string> fields, string key) =>
        fields.GetValueOrDefault(key)?.Split([';', ','], StringSplitOptions.TrimEntries) ?? [];

    internal int[] Map(JobSetting[] assignments, IReadOnlyDictionary<string, FilamentSlot> slots, bool allowMismatch)
    {
        var used = Filaments.ToDictionary(f => f.Id);
        var requested = assignments.ToDictionary(x => ParseId(x.Name), x => x.Value);
        if (used.Count == 0 || !used.Keys.ToHashSet().SetEquals(requested.Keys) || used.Keys.Max() > 256)
            throw new InvalidOperationException("请为所选盘的每种实际使用耗材各指定一次映射。");
        var result = Enumerable.Repeat(-1, used.Keys.Max()).ToArray();
        foreach (var filament in Filaments)
        {
            string id = requested[filament.Id];
            if (!slots.TryGetValue(id, out var slot) || slot.Occupied != true) throw new InvalidOperationException($"料槽 {id} 不存在、为空或占用状态未知。");
            if (!Known(filament.Material) || !Known(slot.Material) || !string.Equals(filament.Material, slot.Material, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"耗材 {filament.Id} 与料槽 {id} 的材质未知或不同。");
            string color = Color(slot.Color);
            if (Color(filament.Color) != color && !allowMismatch) throw new InvalidOperationException($"耗材 {filament.Id} 与料槽 {id} 颜色不同。");
            result[filament.Id - 1] = SlotNumber(id);
        }
        return result;
    }

    private static bool Known(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Equals("unknown", StringComparison.OrdinalIgnoreCase)
        && !value.Equals("generic", StringComparison.OrdinalIgnoreCase) && value != "N/A";

    private static string Color(string? value)
    {
        string? hex = value?.StartsWith('#') == true ? value[1..] : value;
        if (hex?.Length is not (6 or 8) || !hex.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("切片或料槽的颜色未知。");
        return (hex.Length == 6 ? hex + "FF" : hex).ToUpperInvariant();
    }

    private static int SlotNumber(string id)
    {
        var parts = id.Split('/');
        if (parts.Length == 2 && parts[0].StartsWith("ams-", StringComparison.Ordinal) && parts[1].StartsWith("slot-", StringComparison.Ordinal)
            && int.TryParse(parts[0].AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int unit)
            && int.TryParse(parts[1].AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int slot))
        {
            if (unit is >= 0 and < 4 && slot is >= 0 and < 4) return (unit * 4) + slot;
            if (unit is >= 128 and <= 135 && slot == 0) return unit;
        }
        throw new InvalidOperationException($"无法核实 {id} 的协议料槽编号。");
    }
}
