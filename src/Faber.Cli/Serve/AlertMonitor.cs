using System.Text.Json;
using Faber.Sdk;

namespace Faber.Serve;

internal sealed record AlertItem(Guid AlertId, long Code, uint? Attr, DateTimeOffset FirstObservedAt,
    DateTimeOffset ObservedAt, bool Confirmed, DateTimeOffset? ClearedObservedAt = null)
{
    public DateTimeOffset? OccurredAt { get; init; }
    public DateTimeOffset? ClearedAt { get; init; }
}

internal sealed record AlertSource(string Source, string Coverage, DateTimeOffset? ObservedAt,
    AlertItem[] Active, AlertItem[] Cleared)
{
    internal bool SameValues(AlertSource other) => Source == other.Source && Coverage == other.Coverage
        && Active.Length == other.Active.Length && Active.Zip(other.Active).All(pair =>
            pair.First.AlertId == pair.Second.AlertId && pair.First.Confirmed == pair.Second.Confirmed)
        && Cleared.SequenceEqual(other.Cleared);
}

internal sealed record AlertReading(AlertSource[] Sources)
{
    internal bool SameValues(AlertReading? other) => other is not null && Sources.Length == other.Sources.Length
        && Sources.Zip(other.Sources).All(pair => pair.First.SameValues(pair.Second));
}

internal sealed class AlertMonitor
{
    private readonly Dictionary<string, AlertSource> sources = new(StringComparer.Ordinal);

    internal static ProbeAlerts? Read(PrinterObservation observation, CurrentPrinter current)
    {
        var component = observation.Entities.Single(e => e.Id == "printer").Components
            .SingleOrDefault(c => c.Type == FaberComponents.Alerts.Type && c.SchemaVersion == 1);
        if (component is null) return null;
        var alerts = JsonSerializer.Deserialize(component.PayloadJson, ComponentJson.Default.ProbeAlerts);
        if (alerts is not { Sources: { Length: > 0 }, Reports: not null }
            || alerts.Sources.Any(string.IsNullOrWhiteSpace)
            || alerts.Sources.Distinct(StringComparer.Ordinal).Count() != alerts.Sources.Length
            || alerts.Reports.Any(r => r?.Active is null || r.Active.Any(a => a is null)
                || !alerts.Sources.Contains(r.Source, StringComparer.Ordinal))
            || current.ContainsCredential(JsonSerializer.Serialize(alerts, ComponentJson.Default.ProbeAlerts)))
            throw new InvalidOperationException("告警报告无效。");
        return alerts;
    }

    internal AlertReading Observe(ProbeAlerts alerts, bool reconnecting)
    {
        var readings = new List<AlertSource>();
        foreach (var name in alerts.Sources.Order(StringComparer.Ordinal))
        {
            sources[name] = Update(name, alerts, reconnecting);
            readings.Add(sources[name]);
        }
        return new(readings.ToArray());
    }

    private AlertSource Update(string name, ProbeAlerts alerts, bool reconnecting)
    {
        var previous = sources.GetValueOrDefault(name) ?? new(name, "partial", null, [], []);
        var active = previous.Active.ToDictionary(a => new AlertCode(a.Code, a.Attr));
        var cleared = new List<AlertItem>();
        var observed = previous.ObservedAt;
        bool complete = !reconnecting && previous.Coverage == "complete";
        if (reconnecting) MarkUnconfirmed(active);
        foreach (var report in alerts.Reports.Where(r => r.Source == name))
        {
            complete = report.Complete;
            observed = report.ObservedAt;
            if (complete)
            {
                ClearMissing(report, active, cleared);
            }
            else
            {
                MarkUnconfirmed(active);
            }

            foreach (var code in report.Active)
            {
                active[code] = active.TryGetValue(code, out var existing)
                    ? existing with { Confirmed = true, ObservedAt = report.ObservedAt }
                    : new(Guid.NewGuid(), code.Code, code.Attr, report.ObservedAt, report.ObservedAt, true);
            }
        }

        var items = active.Values.OrderBy(a => a.Attr).ThenBy(a => a.Code).ToArray();
        var changes = cleared.Count == 0 ? previous.Cleared : cleared.ToArray();
        return new(name, complete ? "complete" : "partial", observed, items, changes);
    }

    private static void ClearMissing(AlertReport report, Dictionary<AlertCode, AlertItem> active, List<AlertItem> cleared)
    {
        var present = report.Active.ToHashSet();
        foreach (var key in active.Keys.Where(k => !present.Contains(k)).ToArray())
        {
            cleared.Add(active[key] with { ClearedObservedAt = report.ObservedAt, Confirmed = true });
            active.Remove(key);
        }
    }

    private static void MarkUnconfirmed(Dictionary<AlertCode, AlertItem> active)
    {
        foreach (var key in active.Keys)
            active[key] = active[key] with { Confirmed = false };
    }
}
