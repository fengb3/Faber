using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuErrors
{
    private readonly Source[] sources = [new("print_error"), new("mc_print_error_code"), new("hms")];

    public bool HasEvidence => sources.Any(source => source.HasEvidence);
    public string Coverage => sources.All(source => source.IsComplete) ? "complete" : "partial";

    internal ProbeAlerts Probe(List<AlertReport> reports) => new(sources.Select(s => s.Name).ToArray(), reports.ToArray());

    public void Merge(JsonElement print, DateTimeOffset receivedAt, bool full, List<AlertReport>? reports = null)
    {
        foreach (var source in sources)
        {
            if (!print.TryGetProperty(source.Name, out var field))
            {
                if (!full) continue;
                source.ForgetBaseline();
            }
            else if (source.Name == "hms")
            {
                MergeHms(source, field, receivedAt);
            }
            else if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int code))
            {
                source.Update(code == 0 ? [] : [new BambuError(code)], receivedAt, complete: true);
            }
            else
            {
                source.Update([], receivedAt, complete: false);
            }

            reports?.Add(ToReport(source, receivedAt));
        }
    }

    private static AlertReport ToReport(Source source, DateTimeOffset receivedAt)
    {
        // A later pushall can hide an intervening clear and recurrence in the same probe.
        var items = source.Observe().Active ?? [];
        var codes = items.Where(item => source.Name != "print_error" || item.Code is not (0x0300400C or 0x0500400E))
            .Select(item => new AlertCode(item.Code, item.Attr)).ToArray();
        return new(source.Name, receivedAt, source.IsComplete, codes);
    }

    public void AddEntities(SnapshotBuilder builder) =>
        builder.Root.Add("bambu.errors", 1, new BambuErrorObservation(sources.Select(source => source.Observe()).ToArray()),
            BambuErrorsJson.Default.BambuErrorObservation);

    private static void MergeHms(Source source, JsonElement field, DateTimeOffset receivedAt)
    {
        if (field.ValueKind != JsonValueKind.Array)
        {
            source.Update([], receivedAt, complete: false);
            return;
        }

        List<BambuError> decoded = [];
        bool complete = true;
        foreach (var row in field.EnumerateArray())
        {
            if (TryReadUnsigned(row, "attr", out uint attr) && TryReadUnsigned(row, "code", out uint code))
                decoded.Add(new BambuError(code, attr));
            else
                complete = false;
        }

        source.Update(decoded, receivedAt, complete);
    }

    private static bool TryReadUnsigned(JsonElement row, string name, out uint value)
    {
        value = 0;
        return row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.Number && field.TryGetUInt32(out value);
    }

    private sealed class Source(string name)
    {
        // Incomplete reports can add evidence about an item. Only a complete replacement
        // can confirm that a previously observed item has disappeared.
        private readonly Dictionary<(uint? Attr, long Code), BambuError> unresolved = [];
        private readonly Dictionary<(uint? Attr, long Code), BambuError> cleared = [];
        private BambuError[]? active;
        private DateTimeOffset? observedAt;

        public string Name { get; } = name;
        public bool IsComplete { get; private set; }
        public bool HasEvidence => active is not null;

        public void ForgetBaseline()
        {
            unresolved.Clear();
            active = null;
            observedAt = null;
            IsComplete = false;
        }

        public void Update(IEnumerable<BambuError> entries, DateTimeOffset receivedAt, bool complete)
        {
            var presented = entries.DistinctBy(item => (item.Attr, item.Code)).ToDictionary(item => (item.Attr, item.Code));
            if (complete)
            {
                foreach (var (key, item) in unresolved)
                {
                    if (!presented.ContainsKey(key))
                        cleared[key] = item with { ClearedObservedAt = receivedAt };
                }

                unresolved.Clear();
            }

            foreach (var (key, item) in presented)
            {
                unresolved[key] = item;
                cleared.Remove(key);
            }

            active = complete || presented.Count > 0 ? presented.Values.ToArray() : null;
            observedAt = active is null ? null : receivedAt;
            IsComplete = complete;
        }

        public BambuErrorSource Observe() => new(Name, IsComplete ? "complete" : "partial", active switch
        {
            null => "unknown",
            [] => "clear",
            _ => "active",
        }, observedAt, active, cleared.Values.ToArray());
    }
}

internal sealed record BambuErrorObservation(BambuErrorSource[] Sources);

internal sealed record BambuErrorSource(
    string Source, string Coverage, string State, DateTimeOffset? ObservedAt, BambuError[]? Active, BambuError[] Cleared);

internal sealed record BambuError(long Code, uint? Attr = null)
{
    // HMS packs the module, module number and part in attr, and level and message code in code.
    public uint? Module => Attr >> 24;
    public uint? ModuleNumber => (Attr >> 16) & 0xff;
    public uint? Part => (Attr >> 8) & 0xff;
    public long? Level => Attr.HasValue ? Code >> 16 : null;
    public long? MessageCode => Attr.HasValue ? Code & 0xffff : null;

    // The documented report fields provide codes but no device event timestamps.
    public DateTimeOffset? OccurredAt { get; init; }
    public DateTimeOffset? ClearedAt { get; init; }
    public DateTimeOffset? ClearedObservedAt { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BambuErrorObservation))]
internal sealed partial class BambuErrorsJson : JsonSerializerContext;
