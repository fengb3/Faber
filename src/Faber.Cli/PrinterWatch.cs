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
            && SameComponents(other.Components, entity.Components));
    }

    private static bool SameComponents(PrinterComponent[] first, PrinterComponent[] second)
    {
        if (first.Length != second.Length) return false;
        var byType = first.ToDictionary(component => component.Type, StringComparer.Ordinal);
        foreach (var component in second)
        {
            if (!byType.TryGetValue(component.Type, out var other) || component.SchemaVersion != other.SchemaVersion)
                return false;
            if (component.PayloadJson == other.PayloadJson) continue;
            using var before = JsonDocument.Parse(other.PayloadJson);
            using var after = JsonDocument.Parse(component.PayloadJson);
            if (!JsonElement.DeepEquals(before.RootElement, after.RootElement)) return false;
        }
        return true;
    }

    internal static async Task WriteAsync(TextWriter output, PrinterObservation frame, bool markdown, CancellationToken token, string? jobId = null)
    {
        var line = Format(frame, markdown, jobId);
        // Console.Out synchronizes writes and can block before WriteLineAsync even returns a task.
        // Keep a single write in flight and let cancellation release the printer independently.
        var write = Task.Run(async () =>
        {
            try
            {
                await output.WriteLineAsync(line.AsMemory(), token);
                await output.FlushAsync(token);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                return false;
            }
        }, token);
        if (!await write.WaitAsync(token))
            throw new IOException("打印机监看输出失败，请检查终端或输出管道。");
    }

    internal static string Format(PrinterObservation observation, bool markdown, string? jobId = null)
    {
        var details = ObservationOutput.Details(observation) with { JobId = jobId };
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
