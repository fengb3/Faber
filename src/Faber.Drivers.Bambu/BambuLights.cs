using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuLights
{
    private readonly SortedDictionary<string, string?> modes = new(StringComparer.Ordinal);
    private bool completeList;

    public bool HasEvidence => completeList || modes.Count > 0;
    internal IReadOnlyDictionary<string, string?> Modes => modes;

    public string Coverage => completeList && modes.Values.All(mode => mode is not null) ? "complete" : "partial";

    public void Merge(JsonElement print, bool full)
    {
        if (full)
        {
            modes.Clear();
            completeList = false;
        }

        if (!print.TryGetProperty("lights_report", out var list))
            return;
        if (list.ValueKind != JsonValueKind.Array)
        {
            foreach (string node in modes.Keys.ToArray())
                modes[node] = null;

            completeList = false;
            return;
        }
        if (list.GetArrayLength() == 0)
        {
            modes.Clear();
            completeList = true;
            return;
        }

        completeList |= full;
        MergeRows(list);
    }

    private void MergeRows(JsonElement list)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in list.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("node", out var field)
                || ReadString(field) is not { } node)
            {
                completeList = false;
                continue;
            }

            if (!seen.Add(node))
                modes[node] = null;
            else if (row.TryGetProperty("mode", out var mode))
                modes[node] = ReadString(mode);
            else
                modes.TryAdd(node, null);
        }
    }

    public void AddEntities(SnapshotBuilder builder)
    {
        foreach (var (node, mode) in modes)
        {
            string? purpose = node == "chamber_light" ? "chamber" : null;
            builder.Root.AddChild("lights/" + node).Add("bambu.light", 1, new BambuLight(node, purpose, mode),
                BambuLightsJson.Default.BambuLight);
        }
    }

    private static string? ReadString(JsonElement field)
    {
        string? value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

internal sealed record BambuLight(string Node, string? Purpose, string? Mode);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BambuLight))]
internal sealed partial class BambuLightsJson : JsonSerializerContext;
