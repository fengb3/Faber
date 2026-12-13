using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuControlCommandsTests
{
    [Theory]
    [InlineData("bed", "targetCelsius", "120", "set_bed_temp", """{"temp":120}""")]
    [InlineData("nozzle-0", "targetCelsius", "220", "set_nozzle_temp", """{"extruder_index":1,"target_temp":220}""")]
    [InlineData("nozzle-1", "targetCelsius", "0", "set_nozzle_temp", """{"extruder_index":0,"target_temp":0}""")]
    [InlineData("chamber", "targetCelsius", "40", "set_ctt", """{"ctt_val":40}""")]
    [InlineData("chamber", "mode", "heating", "set_airduct", """{"modeId":1,"submode":-1}""")]
    [InlineData("chamber", "mode", "cooling", "set_airduct", """{"modeId":0,"submode":-1}""")]
    [InlineData("fans/part", "speedPercent", "100", "set_fan", """{"fan_index":1,"speed":100}""")]
    [InlineData("fans/left", "speedPercent", "30", "set_fan", """{"fan_index":2,"speed":30}""")]
    [InlineData("fans/right", "speedPercent", "50", "set_fan", """{"fan_index":10,"speed":50}""")]
    [InlineData("fans/exhaust", "speedPercent", "0", "set_fan", """{"fan_index":3,"speed":0}""")]
    public void Each_setting_addresses_only_the_selected_component(
        string target, string property, string value, string command, string fields)
    {
        AssertPacket(new("set", target, property, value), "print", command, fields);
    }

    [Fact]
    public void Bed_without_dedicated_temperature_command_uses_one_formatted_line()
    {
        AssertPacket(new("set", "bed", "targetCelsius", "60"), "print", "gcode_line", """{"param":"M140 S60\n"}""", "0");
    }

    [Fact]
    public void Never_interpolates_raw_input_into_the_bed_command()
    {
        var request = new PrinterControlRequest("set", "bed", "targetCelsius", "30\nM140 S60");
        Assert.Throws<FormatException>(() => BambuControlCommands.Create(request, "74621", new BambuReports()));
    }

    [Fact]
    public void Never_assumes_an_extruder_index_when_the_nozzle_binding_is_missing()
    {
        var request = new PrinterControlRequest("set", "nozzle-0", "targetCelsius", "210");
        Assert.Throws<InvalidOperationException>(() => BambuControlCommands.Create(request, "74621", new BambuReports()));
    }

    [Theory]
    [InlineData("chamber_light", "on")]
    [InlineData("chamber_light2", "off")]
    public void Light_sets_one_named_node_in_the_system_group(string node, string mode)
    {
        AssertPacket(new("set", "lights/" + node, "mode", mode), "system", "ledctrl", $$"""
            {"led_node":"{{node}}","led_mode":"{{mode}}","led_on_time":500,"led_off_time":500,"loop_times":1,"interval_time":1000}
            """);
    }

    [Theory]
    [InlineData("motion/x", "-1", """{"axis":"X","dir":-1,"mode":0}""")]
    [InlineData("motion/x", "10", """{"axis":"X","dir":1,"mode":1}""")]
    [InlineData("motion/y", "-10", """{"axis":"Y","dir":-1,"mode":1}""")]
    [InlineData("motion/y", "1", """{"axis":"Y","dir":1,"mode":0}""")]
    [InlineData("motion/z", "+1", """{"axis":"Z","dir":1,"mode":0}""")]
    [InlineData("motion/z", "-10", """{"axis":"Z","dir":-1,"mode":1}""")]
    public void Jog_preserves_core_xy_direction_and_encodes_the_step(string target, string delta, string fields)
    {
        AssertPacket(new("invoke", target, "jog", delta, "deltaMm"), "print", "xyz_ctrl", fields);
    }

    [Fact]
    public void Never_falls_back_to_gcode_for_jog()
    {
        var request = new PrinterControlRequest("invoke", "motion/x", "jog", "1", "deltaMm");
        Assert.Throws<InvalidOperationException>(() => BambuControlCommands.Create(request, "74621", new BambuReports()));
    }

    private static void AssertPacket(PrinterControlRequest request, string group, string name, string fields, string flags = "C000000000")
    {
        // Deliberately swap the nozzle bindings so using the nozzle ID as an extruder index would fail.
        var reports = new BambuReports("20Ptest");
        string report = $$$"""
            {"print":{"msg":0,"fun":"{{{flags}}}","gcode_state":"IDLE","device":{
                "nozzle":{"exist":3,"info":[{"id":0},{"id":1}]},
                "extruder":{"info":[{"id":0,"hnow":1,"temp":25},{"id":1,"hnow":0,"temp":26}]}
            } }}
            """;
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(report)), DateTimeOffset.UnixEpoch));

        var command = BambuControlCommands.Create(request, "74621", reports);

        Assert.Equal(group, command.Group);
        Assert.Equal(name, command.Command);
        Assert.Null(command.Subcommand);
        var expected = JsonNode.Parse(fields)!.AsObject();
        expected["command"] = name;
        expected["sequence_id"] = "74621";
        Assert.True(JsonNode.DeepEquals(new JsonObject { [group] = expected }, JsonNode.Parse(command.Payload)), command.Payload);
    }
}
