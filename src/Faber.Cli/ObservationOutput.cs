using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Registry;
using Faber.Sdk;
using SuperCli;

namespace Faber;

internal sealed record QueryError(string Code, string Message);
internal sealed record FleetItem(string PrinterName, PrinterStatus? Status, QueryError? Error);
internal sealed record ComponentOutput(string Type, int SchemaVersion, JsonElement Payload);
internal sealed record EntityOutput(string Id, ComponentOutput[] Components);
internal sealed record SectionDiscovery(string ObservedAt, string[] AvailableSections, string AvailableSectionsCoverage);
internal sealed record Inspection(string ObservedAt, SectionResult[] Sections, EntityOutput[] Entities, PrinterRelation[] Relations)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JobId { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(SectionDiscovery))]
[JsonSerializable(typeof(Inspection))]
[JsonSerializable(typeof(FleetItem[]))]
internal partial class ObservationJson : JsonSerializerContext;

internal static class ObservationOutput
{
    public static PrinterStatus Status(RegisteredPrinter p, PrinterObservation observation)
    {
        var data = Summary(observation);
        return new(p.Name, p.Via.ToLowerInvariant(), observation.ObservedAt, data.State, data.JobName,
            data.ProgressPercent, data.Layer, data.TotalLayers, data.RemainingMinutes, data.NozzleCelsius, data.BedCelsius);
    }

    internal static PrintStatus Summary(PrinterObservation observation) =>
        OptionalSummary(observation) ?? throw new InvalidOperationException("驱动没有返回兼容的打印状态摘要。");

    internal static PrintStatus? OptionalSummary(PrinterObservation observation)
    {
        var root = observation.Entities.SingleOrDefault(e => e.Id == "printer");
        var status = root?.Components.SingleOrDefault(c => c.Type == FaberComponents.PrintStatus.Type
            && c.SchemaVersion == FaberComponents.PrintStatus.Version);
        if (status is null) return null;
        PrintStatus data;
        try
        {
            data = JsonSerializer.Deserialize(status.PayloadJson, ComponentJson.Default.PrintStatus)
                ?? throw new InvalidOperationException("驱动没有返回打印状态摘要。");
        }
        catch (JsonException)
        {
#pragma warning disable MA0054 // Parser diagnostics can include private data from the driver payload.
            throw new InvalidOperationException("驱动返回了格式无效的打印状态摘要。");
#pragma warning restore MA0054
        }
        if ((data.NozzleCelsius is double nozzle && !double.IsFinite(nozzle)) ||
            (data.BedCelsius is double bed && !double.IsFinite(bed)))
            throw new InvalidOperationException("驱动返回了无效的温度读数。");
        return data;
    }

    private static ComponentOutput Expand(PrinterComponent component)
    {
        using var payload = JsonDocument.Parse(component.PayloadJson);
        if (payload.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"驱动组件 {component.Type} 的载荷必须是 JSON 对象。");
        return new(component.Type, component.SchemaVersion, payload.RootElement.Clone());
    }

    public static void Discover(PrinterObservation observation, IOutputFormatter formatter)
    {
        var result = new SectionDiscovery(observation.ObservedAt, observation.AvailableSections, observation.AvailableSectionsCoverage);
        WriteInspection(JsonSerializer.Serialize(result, ObservationJson.Default.SectionDiscovery), formatter);
    }

    internal static Inspection Details(PrinterObservation observation) =>
        new(observation.ObservedAt, observation.Sections, observation.Entities.Select(e =>
            new EntityOutput(e.Id, e.Components.Select(Expand).ToArray())).ToArray(), observation.Relations);

    public static void Inspect(PrinterObservation observation, IOutputFormatter formatter)
    {
        var result = Details(observation);
        WriteInspection(JsonSerializer.Serialize(result, ObservationJson.Default.Inspection), formatter);
    }

    internal static void WriteInspection(string json, IOutputFormatter formatter) =>
        Console.WriteLine(formatter.Format == "markdown" ? $"\u0060\u0060\u0060json\n{json}\n\u0060\u0060\u0060" : json);

    public static void Fleet(List<FleetItem> items, IOutputFormatter formatter)
    {
        if (formatter.Format == "markdown")
        {
            foreach (var item in items)
            {
                Console.WriteLine($"## {item.PrinterName}");
                Console.WriteLine(item.Status is { } status ? formatter.Serialize(status) : item.Error!.Message);
            }
        }
        else Console.WriteLine(JsonSerializer.Serialize(items.ToArray(), ObservationJson.Default.FleetItemArray));
    }
}
