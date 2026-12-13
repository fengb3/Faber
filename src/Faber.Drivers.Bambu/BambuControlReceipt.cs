using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal static class BambuControlReceipt
{
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };
    private static readonly string[] ErrorFields = ["errno", "err_code", "error_code"];
    private static readonly string[] Details =
        ["result", .. ErrorFields, "error", "reason", "message", "msg", "err_msg", "errmsg", "error_message", "err_reason"];

    internal static bool HasReceiptFields(JsonElement print) =>
        print.TryGetProperty("result", out _) || print.TryGetProperty("error", out _)
        || ErrorFields.Any(name => print.TryGetProperty(name, out _));

    internal static PrinterControlResult? Parse(ReadOnlySequence<byte> payload, BambuControlCommand command,
        string sequenceId, string accessCode)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, Options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(command.Group, out var reply)
                || reply.ValueKind != JsonValueKind.Object || !Matches(reply, command, sequenceId))
                return null;

            var fields = ReadFields(reply, accessCode);
            return Outcome(reply) switch
            {
                "rejected" => new("rejected", "printer", "打印机拒绝。", command.Command, fields),
                "accepted" => new("accepted", "printer", "设备已接受。", command.Command, fields),
                _ => new("unknown", "printer", "执行结果未知。打印机回执不足以确认结果。", command.Command, fields),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool Matches(JsonElement reply, BambuControlCommand command, string sequenceId)
    {
        if (!reply.TryGetProperty("command", out var name) || name.ValueKind != JsonValueKind.String || !name.ValueEquals(command.Command)
            || !reply.TryGetProperty("sequence_id", out var id) || id.ToString() != sequenceId)
            return false;
        return reply.TryGetProperty("sub_command", out var sub)
            ? command.Subcommand is not null && sub.ValueKind == JsonValueKind.String && sub.ValueEquals(command.Subcommand)
            : command.Subcommand is null;
    }

    private static ControlField[] ReadFields(JsonElement reply, string accessCode)
    {
        List<ControlField> fields = [];
        foreach (var name in Details)
        {
            if (reply.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                fields.Add(new(name, value.ToString().Replace(accessCode, "[已隐藏]", StringComparison.Ordinal)));
        }
        return fields.ToArray();
    }

    private static string Outcome(JsonElement reply)
    {
        string? result = reply.TryGetProperty("result", out var field) ? field.ToString() : null;
        if (string.Equals(result, "fail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result, "rejected", StringComparison.OrdinalIgnoreCase))
            return "rejected";

        // In particular set_ctt can reject with just errno. Keep numeric codes scoped
        // to their command and never infer acceptance from a zero code or an echo.
        bool success = string.Equals(result, "success", StringComparison.OrdinalIgnoreCase);
        return HasError(reply) switch
        {
            true when !success => "rejected",
            false when success => "accepted",
            _ => "unknown",
        };
    }

    private static bool? HasError(JsonElement reply)
    {
        foreach (var name in ErrorFields)
        {
            if (!reply.TryGetProperty(name, out var value))
                continue;
            if (!long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long code))
                return null;
            if (code != 0)
                return true;
        }

        if (reply.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.False && error.ToString() is not ("" or "0"))
            return null;
        return false;
    }
}
