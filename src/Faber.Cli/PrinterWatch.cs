using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Inspection))]
internal partial class WatchJson : JsonSerializerContext;

internal static class PrinterWatch
{
    internal static async IAsyncEnumerable<PrinterObservation> ObserveAsync(IPrinterDriver driver, IPrinterWatchDriver? watch,
        Func<TimeSpan, CancellationToken, Task> delay, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string[] sections = ["status", "temperatures", "errors"];
        PrinterObservation? previous = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (watch is null && previous is not null)
                await delay(TimeSpan.FromSeconds(2), cancellationToken);

            var current = watch is null
                ? await driver.ReadAsync(new([.. sections]), cancellationToken)
                : await watch.NextAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ObservationValidation.Check(current, sections);
            // Streaming drivers own their protocol-specific change detection, including alarm lifetimes.
            if (watch is null && previous is not null && SameContent(previous, current))
                continue;
            previous = current;
            yield return current;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static bool SameContent(PrinterObservation first, PrinterObservation second)
    {
        if (!first.Sections.ToHashSet().SetEquals(second.Sections)
            || !first.Relations.ToHashSet().SetEquals(second.Relations)
            || first.Entities.Length != second.Entities.Length)
            return false;
        var byId = first.Entities.ToDictionary(entity => entity.Id, StringComparer.Ordinal);
        return second.Entities.All(entity => byId.TryGetValue(entity.Id, out var other)
            && other.Components.ToHashSet().SetEquals(entity.Components));
    }

    internal static string Format(PrinterObservation observation, bool markdown)
    {
        var details = ObservationOutput.Details(observation);
        if (!markdown) return JsonSerializer.Serialize(details, WatchJson.Default.Inspection);

        var status = details.Entities.Single(e => e.Id == "printer").Components
            .SingleOrDefault(c => c.Type == FaberComponents.PrintStatus.Type && c.SchemaVersion == FaberComponents.PrintStatus.Version);
        var summary = $"## {details.ObservedAt}";
        if (status is not null)
        {
            var data = ObservationOutput.Summary(observation);
            summary += $" · {data.State ?? "未知"} · 进度 {data.ProgressPercent?.ToString(CultureInfo.InvariantCulture) ?? "?"}%"
                + $" · 喷嘴 {data.NozzleCelsius?.ToString(CultureInfo.InvariantCulture) ?? "?"} °C · 热床 {data.BedCelsius?.ToString(CultureInfo.InvariantCulture) ?? "?"} °C";
        }
        return $"{summary}\n\n```json\n{JsonSerializer.Serialize(details, ObservationJson.Default.Inspection)}\n```";
    }
}
