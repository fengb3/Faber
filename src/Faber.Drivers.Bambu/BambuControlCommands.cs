using System.Globalization;
using System.Text.Json.Nodes;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed record BambuControlCommand(string Group, string Command, string? Subcommand, string Payload);

internal static class BambuControlCommands
{
    // The caller validates availability and limits against the same report before encoding.
    internal static BambuControlCommand Create(PrinterControlRequest request, string sequenceId, BambuReports reports)
    {
        if (request is { Operation: "invoke", Name: "jog", Argument: "deltaMm" } && reports.SupportsAxisControl)
            return Packet("xyz_ctrl", Jog(request.Target, Integer(request.Value)));

        if (request is not { Operation: "set", Argument: null })
            throw new InvalidOperationException("无法生成该操作的控制请求。");

        return (request.Target, request.Name) switch
        {
            ("bed", "targetCelsius") when reports.SupportsBedControl =>
                Packet("set_bed_temp", new() { ["temp"] = Integer(request.Value) }),
            ("bed", "targetCelsius") =>
                Packet("gcode_line", new() { ["param"] = string.Create(CultureInfo.InvariantCulture, $"M140 S{Integer(request.Value)}\n") }),
            ("chamber", "targetCelsius") =>
                Packet("set_ctt", new() { ["ctt_val"] = Integer(request.Value) }),
            (_, "targetCelsius") when reports.GetExtruderIndex(request.Target) is int index =>
                Packet("set_nozzle_temp", new() { ["extruder_index"] = index, ["target_temp"] = Integer(request.Value) }),
            ("chamber", "mode") when request.Value is "cooling" or "heating" =>
                Packet("set_airduct", new() { ["modeId"] = request.Value == "cooling" ? 0 : 1, ["submode"] = -1 }),
            (_, "speedPercent") =>
                Packet("set_fan", new() { ["fan_index"] = FanIndex(request.Target), ["speed"] = Integer(request.Value) }),
            ("lights/chamber_light" or "lights/chamber_light2", "mode") when request.Value is "on" or "off" =>
                Packet("ledctrl", new()
                {
                    ["led_node"] = request.Target["lights/".Length..],
                    ["led_mode"] = request.Value,
                    ["led_on_time"] = 500,
                    ["led_off_time"] = 500,
                    ["loop_times"] = 1,
                    ["interval_time"] = 1000,
                }, "system"),
            _ => throw new InvalidOperationException("无法确定对应的打印机部件和属性。"),
        };

        BambuControlCommand Packet(string command, JsonObject fields, string group = "print")
        {
            fields["command"] = command;
            fields["sequence_id"] = sequenceId;
            return new(group, command, null, new JsonObject { [group] = fields }.ToJsonString());
        }
    }

    private static int Integer(string value) =>
        int.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private static int FanIndex(string target) => target switch
    {
        "fans/part" => 1,
        "fans/left" => 2,
        "fans/exhaust" => 3,
        "fans/right" => 10,
        _ => throw new InvalidOperationException("无法确定对应的风扇编号。"),
    };

    private static JsonObject Jog(string target, int delta)
    {
        string axis = target switch
        {
            "motion/x" => "X",
            "motion/y" => "Y",
            "motion/z" => "Z",
            _ => throw new InvalidOperationException("无法确定点动轴。"),
        };
        int mode = delta switch
        {
            -1 or 1 => 0,
            -10 or 10 => 1,
            _ => throw new InvalidOperationException("无法确定点动步长。"),
        };
        return new() { ["axis"] = axis, ["dir"] = Math.Sign(delta), ["mode"] = mode };
    }
}
