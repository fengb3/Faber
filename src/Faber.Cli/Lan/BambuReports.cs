using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Faber.Lan;

internal sealed record PrinterTelemetry(
    string? State, string? JobName, int? ProgressPercent, int? Layer, int? TotalLayers,
    int? RemainingMinutes, double? NozzleCelsius, double? BedCelsius, DateTimeOffset ObservedAt);

internal sealed class BambuReports
{
    private string? subtaskName;
    private string? gcodeFile;

    public PrinterTelemetry? Latest { get; private set; }
    public bool HasFullReport { get; private set; }

    public void Merge(ReadOnlySequence<byte> payload, DateTimeOffset receivedAt)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("print", out var print)
                || print.ValueKind != JsonValueKind.Object)
                return;

            if (print.TryGetProperty("command", out var command)
                && (command.ValueKind != JsonValueKind.String || !command.ValueEquals("push_status")))
                return;

            // A msg=0 report replaces the baseline. A msg=1 report only includes changes.
            var kind = ReadInt(print, "msg", null);
            var full = kind == 0 || (kind is null && command.ValueKind == JsonValueKind.String);
            var previous = full ? null : Latest;
            subtaskName = ReadString(print, "subtask_name", full ? null : subtaskName);
            gcodeFile = ReadString(print, "gcode_file", full ? null : gcodeFile);
            Latest = new PrinterTelemetry(
                ReadString(print, "gcode_state", previous?.State),
                subtaskName ?? gcodeFile,
                ReadInt(print, "mc_percent", previous?.ProgressPercent, 100),
                ReadInt(print, "layer_num", previous?.Layer),
                ReadInt(print, "total_layer_num", previous?.TotalLayers),
                ReadInt(print, "mc_remaining_time", previous?.RemainingMinutes),
                ReadTemperature(print, "nozzle_temper", previous?.NozzleCelsius),
                ReadTemperature(print, "bed_temper", previous?.BedCelsius),
                receivedAt);

            HasFullReport |= full;
        }
        catch (JsonException)
        {
            // Wait for the next report if a payload is incomplete or malformed.
        }
    }

    private static string? ReadString(JsonElement print, string name, string? previous)
    {
        if (!print.TryGetProperty(name, out var field))
            return previous;
        var value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? ReadInt(JsonElement print, string name, int? previous, int maximum = int.MaxValue)
    {
        if (!print.TryGetProperty(name, out var field))
            return previous;
        return int.TryParse(field.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= 0 && value <= maximum ? value : null;
    }

    private static double? ReadTemperature(JsonElement print, string name, double? previous)
    {
        if (!print.TryGetProperty(name, out var field))
            return previous;
        return double.TryParse(field.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) ? value : null;
    }
}
