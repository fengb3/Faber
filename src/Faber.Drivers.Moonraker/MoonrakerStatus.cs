using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Moonraker;

internal static class MoonrakerStatus
{
    public static PrinterSnapshot Parse(JsonElement response, DateTimeOffset observedAt)
    {
        var status = Property(Property(response, "result"), "status");
        if (status.ValueKind != JsonValueKind.Object || !status.EnumerateObject().MoveNext())
            throw new IOException("Moonraker 返回的响应缺少状态数据。请检查 Klipper 是否就绪。");

        var print = Property(status, "print_stats");
        var layerInfo = Property(print, "info");
        string? klipperState = Text(Property(status, "webhooks"), "state");
        string? state = klipperState is not (null or "ready") ? klipperState : Text(print, "state") ?? klipperState;
        int? progress = Progress(Property(status, "display_status")) ?? Progress(Property(status, "virtual_sdcard"));

        return new PrinterSnapshot(state, Text(print, "filename"), progress,
            Count(layerInfo, "current_layer"), Count(layerInfo, "total_layer"), RemainingMinutes: null,
            Number(Property(status, "extruder"), "temperature"), Number(Property(status, "heater_bed"), "temperature"),
            observedAt);
    }

    private static JsonElement Property(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement parent, string name) =>
        Property(parent, name) is { ValueKind: JsonValueKind.String } value
            && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static int? Count(JsonElement parent, string name) =>
        Property(parent, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt32(out int count) && count >= 0 ? count : null;

    private static double? Number(JsonElement parent, string name) =>
        Property(parent, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

    private static int? Progress(JsonElement parent) =>
        Number(parent, "progress") is >= 0 and <= 1 and { } progress
            ? (int)Math.Round(progress * 100, MidpointRounding.AwayFromZero) : null;
}
