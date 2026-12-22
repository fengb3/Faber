using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Serve;

internal sealed record PartGroup(string ObservedAt, string Coverage, PartItem[] Items);
internal sealed record PartItem(string Id, string Type, Dictionary<string, JsonElement> Values,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentId = null);

internal static class PartReadings
{
    internal static readonly string[] Keys = ["temperature", "fans", "lights", "feeders", "cameras"];

    private static readonly Dictionary<string, (string Key, string[] Fields)> Schemas = new(StringComparer.Ordinal)
    {
        ["faber.thermal-zone"] = ("temperature", ["celsius", "targetCelsius"]),
        ["faber.temperature"] = ("temperature", ["celsius"]),
        ["faber.fan"] = ("fans", ["partId", "position", "purpose", "speedPercent", "unit", "manualControl", "forcedOff"]),
        ["faber.light"] = ("lights", ["node", "purpose", "mode"]),
        ["faber.filament-feeder"] = ("feeders", []),
        ["faber.filament-slot"] = ("feeders", ["occupied", "material", "color"]),
        ["faber.camera"] = ("cameras", ["name", "resolution", "current", "available", "snapshot", "live"])
    };

    internal static Dictionary<string, JsonElement> Project(PrinterObservation observation, Func<string, bool> sensitive, Guid? printer = null)
    {
        var groups = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var slotParents = SlotParents(observation);
        foreach (var section in observation.Sections)
        {
            string key = section.Section == "temperatures" ? "temperature" : section.Section;
            if (!Keys.Contains(key, StringComparer.Ordinal)) continue;
            var items = new List<PartItem>();
            foreach (var entity in observation.Entities.OrderBy(e => e.Id, StringComparer.Ordinal))
            {
                foreach (var component in entity.Components)
                {
                    if (component.SchemaVersion != 1 || !Schemas.TryGetValue(component.Type, out var schema)
                        || schema.Key != key) continue;
                    items.Add(ProjectItem(entity.Id, component, schema.Fields, sensitive, printer,
                        slotParents.GetValueOrDefault(entity.Id)));
                }
            }
            var group = new PartGroup(observation.ObservedAt, section.Coverage, items.ToArray());
            groups[key] = JsonSerializer.SerializeToElement(group, ApiJson.Default.PartGroup);
        }
        return groups;
    }

    private static Dictionary<string, string> SlotParents(PrinterObservation observation)
    {
        var feederIds = observation.Entities.Where(e => e.Components.Any(c =>
            c is { Type: "faber.filament-feeder", SchemaVersion: 1 })).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        return observation.Relations.Where(r => r.Kind == "contains" && feederIds.Contains(r.From))
            .Distinct().GroupBy(r => r.To, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().From, StringComparer.Ordinal);
    }

    private static PartItem ProjectItem(string id, PrinterComponent component, string[] fields, Func<string, bool> sensitive,
        Guid? printer, string? parentId)
    {
        if (sensitive(id)) throw new InvalidOperationException("部件编号含有认证数据。");
        using var payload = JsonDocument.Parse(component.PayloadJson);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in fields)
        {
            if (!payload.RootElement.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array || sensitive(value.ToString()))
                throw new InvalidOperationException("部件读数无效。");
            values[name] = value.Clone();
        }
        if (component.Type == "faber.camera" && printer is { } key && CameraHttp.Path(key, id) is { } path)
        {
            AddUrl(values, path, "snapshot");
            AddUrl(values, path, "live");
        }
        return new(id, component.Type, values, component.Type == "faber.filament-slot" ? parentId : null);
    }

    private static void AddUrl(Dictionary<string, JsonElement> values, string path, string operation)
    {
        if (values.GetValueOrDefault(operation).ValueKind == JsonValueKind.True)
            values[operation + "Url"] = JsonSerializer.SerializeToElement(path + "/" + operation, ApiJson.Default.String);
    }

    internal static void Apply(Feed feed, Dictionary<string, JsonElement>? groups)
    {
        foreach (var key in Keys)
        {
            var previous = feed.Data.GetValueOrDefault(key);
            if (groups is null)
            {
                if (previous.HasValue) feed.Changed.Add(key);
                feed.Data.Remove(key);
            }
            else if (groups.TryGetValue(key, out var group))
            {
                if (previous is not { } old || old.GetProperty("coverage").GetString() != group.GetProperty("coverage").GetString()
                    || !JsonElement.DeepEquals(old.GetProperty("items"), group.GetProperty("items")))
                    feed.Changed.Add(key);
                feed.Data[key] = group;
            }
        }
    }
}
