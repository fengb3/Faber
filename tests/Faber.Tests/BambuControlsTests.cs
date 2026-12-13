using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuControlsTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 13, 12, 30, 0, TimeSpan.Zero);
    private const string Baseline = """
        {"print":{"msg":0,"gcode_state":"IDLE","home_flag":7,"fun":"c000000000",
          "lights_report":[{"node":"chamber_light","mode":"off"},{"node":"other","mode":"on"}],
          "device":{"bed_temp":3932185,"ctc":{"info":{"temp":22}},
            "nozzle":{"exist":3,"info":[{"id":0},{"id":1}]},
            "extruder":{"info":[{"id":1,"hnow":0,"temp":14418140},{"id":0,"hnow":1,"temp":5898400}]},
            "airduct":{"parts":[{"id":16,"state":0},{"id":32,"state":30},{"id":160,"state":50},{"id":48,"state":0}],
              "modeCur":0,"modeList":[{"modeId":0,"ctrl":[16,32,48,160]},{"modeId":1,"ctrl":[16,48,160]}]}}}}
        """;

    [Fact]
    public void Control_metadata_is_limited_to_supported_models_targets_and_requested_sections()
    {
        var reports = Reports();
        Assert.Empty(Assert.Single(reports.Observe([]).Entities).Components);
        AssertNoControls(reports.Observe(["status", "toolheads", "feeders"]));
        AssertNoControls(Reports("31B").Observe(["temperatures", "fans", "chamber", "lights", "motion"]));
        var lights = reports.Observe(["lights"]);
        Assert.Equal(["off", "on"], Assert.Single(Controls(lights, "lights/chamber_light").Properties).Values!);
        Assert.Single(lights.Entities.Single(e => e.Id == "lights/other").Components);
        Assert.NotNull(BambuControls.Validate(reports, new("set", "lights/other", "mode", "on")));
        var temperatures = reports.Observe(["temperatures"]);
        Assert.Equal("targetCelsius", Assert.Single(Controls(temperatures, "chamber").Properties).Name);
        var combined = reports.Observe(["temperatures", "chamber"]);
        Assert.Equal(2, Controls(combined, "chamber").Properties.Length);
    }

    [Fact]
    public void Rejects_deltas_without_a_baseline_and_conflicting_or_revoked_model_information()
    {
        var reports = new BambuReports("20P");
        var request = new PrinterControlRequest("set", "bed", "targetCelsius", "60");
        Merge(reports, """{"print":{"msg":1,"device":{"bed_temp":25}}}""");
        Assert.NotNull(BambuControls.Validate(reports, request));
        Merge(reports, Baseline);
        Assert.Null(BambuControls.Validate(reports, request));
        Merge(reports, """{"print":{"msg":1,"printer_type":"N7"}}""");
        Assert.NotNull(BambuControls.Validate(reports, request));
        AssertNoControls(reports.Observe(["temperatures"]));
    }

    [Theory]
    [InlineData("bed", "targetCelsius", "0", true)]
    [InlineData("bed", "targetCelsius", "120", true)]
    [InlineData("bed", "targetCelsius", "121", false)]
    [InlineData("bed", "targetCelsius", "60\n", false)]
    [InlineData("bed", "targetCelsius", "60.0", false)]
    [InlineData("nozzle-0", "targetCelsius", "300", true)]
    [InlineData("nozzle-1", "targetCelsius", "301", false)]
    [InlineData("nozzle-2", "targetCelsius", "220", false)]
    [InlineData("fans/left", "speedPercent", "100", true)]
    [InlineData("fans/right", "speedPercent", "11", false)]
    [InlineData("fans/part", "speedPercent", "0", true)]
    [InlineData("fans/exhaust", "speedPercent", "-10", false)]
    [InlineData("lights/chamber_light", "mode", "on", true)]
    [InlineData("lights/chamber_light", "mode", "flashing", false)]
    [InlineData("chamber", "mode", "heating", true)]
    [InlineData("chamber", "mode", "fullCooling", false)]
    [InlineData("chamber", "Mode", "heating", false)]
    public void Checks_target_property_and_value_against_the_same_advertised_constraints(
        string target, string property, string value, bool valid)
    {
        var request = new PrinterControlRequest("set", target, property, value);
        Assert.Equal(valid, BambuControls.Validate(Reports(), request) is null);
    }

    [Fact]
    public void Temperature_range_only_deltas_narrow_each_advertised_limit_and_the_preflight()
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":1,"bed_temp_range":[15,85],"nozzle_temp_range":[50,260]}}""");
        Merge(reports, """{"print":{"msg":1,"gcode_state":"FINISH"}}""");
        var observation = reports.Observe(["temperatures"]);
        var bed = Assert.Single(Controls(observation, "bed").Properties);
        Assert.Equal(15, bed.Minimum);
        Assert.Equal(85, bed.Maximum);
        Assert.NotNull(BambuControls.Validate(reports, new("set", "bed", "targetCelsius", "0")));
        Assert.Null(BambuControls.Validate(reports, new("set", "bed", "targetCelsius", "85")));
        Assert.NotNull(BambuControls.Validate(reports, new("set", "bed", "targetCelsius", "86")));
        foreach (string target in new[] { "nozzle-0", "nozzle-1" })
        {
            var nozzle = Assert.Single(Controls(observation, target).Properties);
            Assert.Equal(50, nozzle.Minimum);
            Assert.Equal(260, nozzle.Maximum);
            Assert.NotNull(BambuControls.Validate(reports, new("set", target, "targetCelsius", "49")));
            Assert.Null(BambuControls.Validate(reports, new("set", target, "targetCelsius", "260")));
            Assert.NotNull(BambuControls.Validate(reports, new("set", target, "targetCelsius", "261")));
        }

        Merge(reports, """{"print":{"msg":1,"bed_temp_range":[0,200],"nozzle_temp_range":[0,500]}}""");
        observation = reports.Observe(["temperatures"]);
        Assert.Equal(120, Assert.Single(Controls(observation, "bed").Properties).Maximum);
        Assert.Equal(300, Assert.Single(Controls(observation, "nozzle-1").Properties).Maximum);
    }

    [Fact]
    public void Only_advertised_chamber_setpoints_survive_intersection_with_device_limits()
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"modeCur":1}}}}""");
        Merge(reports, """{"print":{"msg":1,"support_chamber_temp_edit_range":[42,44]}}""");
        var chamber = Controls(reports.Observe(["chamber"]), "chamber");
        var target = chamber.Properties.Single(p => p.Name == "targetCelsius");
        Assert.Equal(["42", "43", "44"], target.Values!);
        Assert.NotNull(BambuControls.Validate(reports, new("set", "chamber", "targetCelsius", "0")));
        Assert.Null(BambuControls.Validate(reports, new("set", "chamber", "targetCelsius", "42")));
        Assert.NotNull(BambuControls.Validate(reports, new("set", "chamber", "targetCelsius", "45")));
        Merge(reports, """{"print":{"msg":1,"support_chamber_temp_edit_range":[1,39]}}""");
        Assert.False(Assert.Single(Controls(reports.Observe(["temperatures"]), "chamber").Properties).Available);
    }

    [Theory]
    [InlineData("bed_temp_range", "bed", "null")]
    [InlineData("bed_temp_range", "bed", "[20,10]")]
    [InlineData("bed_temp_range", "bed", "[121,150]")]
    [InlineData("nozzle_temp_range", "nozzle-0", "[0]")]
    [InlineData("nozzle_temp_range", "nozzle-1", "[0,230.5]")]
    [InlineData("nozzle_temp_range", "nozzle-1", "[0,210,250]")]
    [InlineData("support_chamber_temp_edit_range", "chamber", "[0,\"65\"]")]
    public void Invalid_or_disjoint_temperature_ranges_lock_the_affected_target_until_replaced(
        string field, string target, string range)
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"modeCur":1}}}}""");
        Merge(reports, $$$"""{"print":{"msg":1,"{{{field}}}":{{{range}}}}}""");
        var descriptor = Assert.Single(Controls(reports.Observe(["temperatures"]), target).Properties);
        Assert.False(descriptor.Available);
        var request = new PrinterControlRequest("set", target, "targetCelsius", "40");
        Assert.Equal(descriptor.Reason, BambuControls.Validate(reports, request));
        Merge(reports, $$$"""{"print":{"msg":1,"{{{field}}}":[0,60]}}""");
        Assert.Null(BambuControls.Validate(reports, request));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("\"8\"")]
    [InlineData("8.1")]
    public void An_absent_hotend_or_bad_flag_blocks_only_the_bound_nozzle_until_explicit_recovery(string info)
    {
        var reports = Reports();
        var request = new PrinterControlRequest("set", "nozzle-0", "targetCelsius", "210");
        Merge(reports, $$$"""
            {"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"info":{{{info}}} }]}} }}
            """);
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"hnow":0,"temp":30}]}}}}""");
        var descriptor = Assert.Single(Controls(reports.Observe(["temperatures"]), "nozzle-0").Properties);
        Assert.False(descriptor.Available);
        Assert.Contains("安装", descriptor.Reason, StringComparison.Ordinal);
        Assert.Equal(descriptor.Reason, BambuControls.Validate(reports, request));
        Assert.Null(BambuControls.Validate(reports, request with { Target = "nozzle-1" }));
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"info":10}]}}}}""");
        Assert.Null(BambuControls.Validate(reports, request));
    }

    [Fact]
    public void A_camera_baseline_cannot_authorize_commands_from_a_delta()
    {
        var reports = new BambuReports("20P");
        Merge(reports, """{"print":{"msg":0,"ipcam":{"current_liveview":4}}}""");
        Merge(reports, """{"print":{"msg":1,"gcode_state":"IDLE","home_flag":7,"fun":"c000000000"}}""");
        AssertNoControls(reports.Observe(["motion"]));
        Assert.NotNull(BambuControls.Validate(reports, new("invoke", "motion/x", "jog", "1", "deltaMm")));
    }

    [Fact]
    public void Requires_one_unambiguous_extruder_per_selected_nozzle()
    {
        var reports = Reports();
        Assert.Equal(1, reports.GetExtruderIndex("nozzle-0"));
        Assert.Equal(0, reports.GetExtruderIndex("nozzle-1"));
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":0,"hnow":0,"temp":25}]}}}}""");
        Assert.Null(reports.GetExtruderIndex("nozzle-0"));
        var controls = Controls(reports.Observe(["temperatures"]), "nozzle-0");
        var descriptor = Assert.Single(controls.Properties);
        Assert.False(descriptor.Available);
        Assert.Equal(descriptor.Reason, BambuControls.Validate(reports, new("set", "nozzle-0", "targetCelsius", "200")));
    }

    [Theory]
    [InlineData("""[{"id":16,"hnow":0,"temp":25}]""")]
    [InlineData("""[{"id":17,"hnow":0,"temp":25}]""")]
    [InlineData("""[{"id":0,"hnow":1,"temp":25},{"id":0,"hnow":0,"temp":25}]""")]
    public void Invalid_or_duplicated_extruder_ids_cannot_address_a_nozzle(string tools)
    {
        var reports = Reports();
        Merge(reports, $$$"""
            {"print":{"msg":0,"device":{"nozzle":{"exist":1,"info":[{"id":0}]},"extruder":{"info":{{{tools}}} } } }}
            """);
        Assert.NotNull(BambuControls.Validate(reports, new("set", "nozzle-0", "targetCelsius", "210")));
    }

    [Fact]
    public void A_duplicate_extruder_in_a_delta_invalidates_an_earlier_binding_until_the_next_baseline()
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1},{"id":1,"hnow":1}]}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"extruder":{"info":[{"id":1,"temp":20}]}}}}""");
        var request = new PrinterControlRequest("set", "nozzle-0", "targetCelsius", "210");
        Assert.NotNull(BambuControls.Validate(reports, request));
        Assert.Null(BambuControls.Readback(reports, request).Matches);
        Merge(reports, Baseline);
        Assert.Null(BambuControls.Validate(reports, request));
    }

    [Fact]
    public void Applies_the_reported_fan_range_to_only_its_own_target_and_retains_it_across_deltas()
    {
        var reports = Reports();
        // Minimum 25%, maximum 85%. The supported 10% steps run from 30% to 80%.
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"parts":[{"id":32,"range":5570585}]}}}}""");
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"parts":[{"id":32,"state":50}]}}}}""");
        var descriptor = Assert.Single(Controls(reports.Observe(["fans"]), "fans/left").Properties);
        Assert.Equal(30, descriptor.Minimum);
        Assert.Equal(80, descriptor.Maximum);
        var request = new PrinterControlRequest("set", "fans/left", "speedPercent", "20");
        Assert.NotNull(BambuControls.Validate(reports, request));
        Assert.Null(BambuControls.Validate(reports, request with { Value = "30" }));
        Assert.Null(BambuControls.Validate(reports, request with { Target = "fans/right" }));
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"parts":[{"id":32,"range":-1}]}}}}""");
        Assert.NotNull(BambuControls.Validate(reports, request with { Value = "30" }));
    }

    [Fact]
    public void Forced_off_and_malformed_permissions_cannot_authorize_a_fan()
    {
        var reports = Reports();
        var request = new PrinterControlRequest("set", "fans/right", "speedPercent", "20");
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"modeList":[{"modeId":0,"ctrl":[160],"off":[160]}]}}}}""");
        Assert.NotNull(BambuControls.Validate(reports, request));
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"modeList":[{"modeId":0,"ctrl":[160],"off":null}]}}}}""");
        Assert.NotNull(BambuControls.Validate(reports, request));
    }

    [Fact]
    public void Mode_changes_lock_the_managed_fan_and_enable_chamber_heat_without_implicit_switching()
    {
        var reports = Reports();
        var chamber = new PrinterControlRequest("set", "chamber", "targetCelsius", "40");
        var left = new PrinterControlRequest("set", "fans/left", "speedPercent", "30");
        Assert.NotNull(BambuControls.Validate(reports, chamber));
        Assert.Null(BambuControls.Validate(reports, left));
        Merge(reports, """{"print":{"msg":1,"device":{"airduct":{"modeCur":1}}}}""");
        var descriptor = Assert.Single(Controls(reports.Observe(["fans"]), left.Target).Properties);
        Assert.False(descriptor.Available);
        Assert.Contains("设备管理", descriptor.Reason, StringComparison.Ordinal);
        Assert.Equal(descriptor.Reason, BambuControls.Validate(reports, left));
        Assert.Null(BambuControls.Validate(reports, left with { Target = "fans/right" }));
        Assert.Null(BambuControls.Validate(reports, chamber));
        Assert.Null(BambuControls.Validate(reports, chamber with { Value = "65" }));
        Assert.Null(BambuControls.Validate(reports, chamber with { Value = "0" }));
        Assert.NotNull(BambuControls.Validate(reports, chamber with { Value = "39" }));
        Assert.NotNull(BambuControls.Validate(reports, chamber with { Value = "66" }));
        Merge(reports, """{"print":{"msg":1,"support_chamber_temp_edit":false}}""");
        Assert.NotNull(BambuControls.Validate(reports, chamber));
    }

    [Theory]
    [InlineData("RUNNING")]
    [InlineData("PAUSE")]
    [InlineData("UNKNOWN")]
    [InlineData("")]
    public void Mode_and_motion_keep_their_allowed_values_but_lock_when_idle_cannot_be_confirmed(string state)
    {
        var reports = Reports();
        Merge(reports, $$$"""{"print":{"msg":1,"gcode_state":"{{{state}}}"}}""");
        var read = reports.Observe(["chamber", "motion"]);
        var mode = Controls(read, "chamber").Properties.Single(p => p.Name == "mode");
        Assert.Equal(["cooling", "heating"], mode.Values!);
        Assert.False(mode.Available);
        Assert.Equal(mode.Reason, BambuControls.Validate(reports, new("set", "chamber", "mode", "heating")));
        var jog = Assert.Single(Controls(read, "motion/y").Actions);
        Assert.False(jog.Available);
        Assert.Equal(jog.Reason, BambuControls.Validate(reports, new("invoke", "motion/y", "jog", "-10", "deltaMm")));
    }

    [Fact]
    public void Signed_homing_flags_only_unlock_axes_with_their_own_bit_set()
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":1,"home_flag":-1066969699}}""");
        var request = new PrinterControlRequest("invoke", "motion/x", "jog", "1", "deltaMm");
        Assert.Null(BambuControls.Validate(reports, request));
        Assert.NotNull(BambuControls.Validate(reports, request with { Target = "motion/y" }));
        Assert.Null(BambuControls.Validate(reports, request with { Target = "motion/z" }));
        Merge(reports, """{"print":{"msg":1,"home_flag":-1066969697,"gcode_state":"RUNNING"}}""");
        Assert.NotNull(BambuControls.Validate(reports, request));
    }

    [Fact]
    public void Jog_checks_the_selected_axis_homing_hardware_flags_and_signed_steps()
    {
        var reports = Reports();
        var jog = new PrinterControlRequest("invoke", "motion/z", "jog", "+1", "deltaMm");
        Assert.True(reports.SupportsAxisControl);
        Assert.True(reports.SupportsBedControl);
        Assert.Null(BambuControls.Validate(reports, jog));
        Assert.Null(BambuControls.Validate(reports, jog with { Value = "-10" }));
        Assert.NotNull(BambuControls.Validate(reports, jog with { Value = "0" }));
        Assert.NotNull(BambuControls.Validate(reports, jog with { Value = "5" }));
        Assert.NotNull(BambuControls.Validate(reports, jog with { Argument = "distance" }));
        Assert.NotNull(BambuControls.Validate(reports, jog with { Operation = "set" }));
        Assert.Contains("热床下降", Assert.Single(Controls(reports.Observe(["motion"]), "motion/z").Actions).Description,
            StringComparison.Ordinal);
        Merge(reports, """{"print":{"msg":1,"home_flag":3,"fun":"4000000000"}}""");
        Assert.NotNull(BambuControls.Validate(reports, jog));
        Assert.Null(BambuControls.Validate(reports, jog with { Target = "motion/x" }));
        Assert.False(reports.SupportsBedControl);
        Merge(reports, """{"print":{"msg":1,"home_flag":null}}""");
        Assert.NotNull(BambuControls.Validate(reports, jog with { Target = "motion/x" }));
        Merge(reports, """{"print":{"msg":1,"home_flag":7,"fun":"invalid"}}""");
        Assert.NotNull(BambuControls.Validate(reports, jog));
    }

    [Theory]
    [InlineData("bed", "targetCelsius", "60", "60", true)]
    [InlineData("nozzle-0", "targetCelsius", "220", "220", true)]
    [InlineData("nozzle-1", "targetCelsius", "160", "90", false)]
    [InlineData("fans/left", "speedPercent", "50", "30", false)]
    [InlineData("fans/right", "speedPercent", "50", "50", true)]
    [InlineData("chamber", "mode", "heating", "cooling", false)]
    [InlineData("chamber", "targetCelsius", "0", "0", true)]
    [InlineData("lights/chamber_light", "mode", "on", "off", false)]
    public void Matches_the_target_field_on_the_requested_entity_only(
        string target, string property, string value, string actual, bool matches)
    {
        var result = BambuControls.Readback(Reports(), new("set", target, property, value));
        Assert.Equal(actual, result.Actual);
        Assert.Equal(matches, result.Matches);
        Assert.Equal(ObservedAt, DateTimeOffset.Parse(result.ObservedAt!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Duplicate_light_nodes_neither_authorize_nor_confirm_a_change_until_the_next_clear_reading()
    {
        var reports = Reports();
        var request = new PrinterControlRequest("set", "lights/chamber_light", "mode", "on");
        Merge(reports, """
            {"print":{"msg":1,"lights_report":[{"node":"chamber_light","mode":"off"},{"node":"chamber_light","mode":"on"}]}}
            """);
        Assert.NotNull(BambuControls.Validate(reports, request));
        Assert.Null(BambuControls.Readback(reports, request).Matches);
        Merge(reports, """{"print":{"msg":1,"lights_report":[{"node":"chamber_light","mode":"on"}]}}""");
        Assert.Null(BambuControls.Validate(reports, request));
        Assert.True(BambuControls.Readback(reports, request).Matches);
    }

    [Fact]
    public void A_fresh_mode_reading_without_a_mode_list_can_confirm_the_value_but_cannot_authorize_a_switch()
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE","device":{"airduct":{"modeCur":1}}}}""");
        var request = new PrinterControlRequest("set", "chamber", "mode", "heating");
        Assert.True(BambuControls.Readback(reports, request).Matches);
        Assert.NotNull(BambuControls.Validate(reports, request));
    }

    [Fact]
    public void Missing_readings_and_unknown_travel_do_not_confirm_execution()
    {
        var reports = Reports();
        Merge(reports, """{"print":{"msg":0,"gcode_state":"FINISH"}}""");
        Assert.Null(BambuControls.Readback(reports, new("set", "bed", "targetCelsius", "0")).Matches);
        Assert.Null(BambuControls.Readback(reports, new("invoke", "motion/z", "jog", "1", "deltaMm")).Matches);
    }

    private static BambuReports Reports(string prefix = "20P")
    {
        var reports = new BambuReports(prefix);
        Merge(reports, Baseline);
        return reports;
    }

    private static void Merge(BambuReports reports, string json) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), ObservedAt));

    private static PrinterControls Controls(PrinterObservation observation, string id)
    {
        var entity = Assert.Single(observation.Entities, e => e.Id == id);
        var component = Assert.Single(entity.Components, c => c.Type == FaberComponents.Controls.Type);
        return JsonSerializer.Deserialize(component.PayloadJson, FaberComponents.Controls.JsonType)!;
    }

    private static void AssertNoControls(PrinterObservation observation) =>
        Assert.DoesNotContain(observation.Entities.SelectMany(e => e.Components), c => c.Type == FaberComponents.Controls.Type);
}
