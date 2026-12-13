using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuMotionTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("5", true, false, true)]
    [InlineData("0", true, true, true)]
    [InlineData("2147483653", true, false, true)]
    [InlineData("2147483648", false, false, false)]
    [InlineData("-1066969697", true, true, true)]
    [InlineData("-1066969699", true, false, true)]
    [InlineData("-2147483648", false, false, false)]
    [InlineData("4294967295", true, true, true)]
    public void Interprets_axis_bits_and_explicit_zero_without_inventing_positions(
        string flag, bool xHomed, bool yHomed, bool zHomed)
    {
        var reports = new BambuReports();
        Merge(reports, $$$"""{"print":{"msg":1,"home_flag":{{{flag}}},"z_bias":0.3}}""");

        var discovery = reports.Observe([]);
        Assert.Equal(["status", "motion"], discovery.AvailableSections);
        Assert.Empty(Assert.Single(discovery.Entities).Components);

        var observation = reports.Observe(["motion"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        AssertAxis(observation, "x", xHomed);
        AssertAxis(observation, "y", yHomed);
        AssertAxis(observation, "z", zHomed);
    }

    [Fact]
    public void Reuses_task_state_without_treating_it_as_evidence_of_homing()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"gcode_state":"RUNNING","z_bias":0.3,"layer_num":17}}""");

        var observation = reports.Observe(["motion"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        var state = Payload(observation, "printer", "bambu.motion").GetProperty("state").GetString();
        Assert.Equal("RUNNING", state);
        AssertAxis(observation, "x", null);
        AssertAxis(observation, "y", null);
        AssertAxis(observation, "z", null);
        Assert.Equal("status", Assert.Single(reports.Observe([]).AvailableSections));
    }

    [Fact]
    public void Retains_homing_across_an_unrelated_delta_and_resets_it_at_a_new_full_baseline()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"gcode_state":"RUNNING","home_flag":5}}""");
        Merge(reports, """{"print":{"msg":1,"gcode_state":"PAUSE"}}""");

        var observation = reports.Observe(["motion"]);
        Assert.Equal("PAUSE", Payload(observation, "printer", "bambu.motion").GetProperty("state").GetString());
        AssertAxis(observation, "x", true);
        AssertAxis(observation, "y", false);
        AssertAxis(observation, "z", true);

        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE"}}""");
        observation = reports.Observe(["motion"]);
        AssertAxis(observation, "x", null);
        AssertAxis(observation, "y", null);
        AssertAxis(observation, "z", null);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("-1")]
    [InlineData("-2147483649")]
    [InlineData("4294967296")]
    [InlineData("1.5")]
    [InlineData("\"5\"")]
    public void Invalid_homing_flags_clear_previous_values(string flag)
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"home_flag":5}}""");
        Merge(reports, $$$"""{"print":{"msg":1,"home_flag":{{{flag}}}}}""");

        var observation = reports.Observe(["motion"]);
        AssertAxis(observation, "x", null);
        AssertAxis(observation, "y", null);
        AssertAxis(observation, "z", null);
    }

    private static void AssertAxis(PrinterObservation observation, string axis, bool? homed)
    {
        var payload = Payload(observation, "motion/" + axis, "bambu.axis");
        Assert.Equal("mm", payload.GetProperty("unit").GetString());
        var positionField = payload.GetProperty("position");
        double? position = positionField.ValueKind == JsonValueKind.Null ? null : positionField.GetDouble();
        Assert.Null(position);
        var homedField = payload.GetProperty("homed");
        Assert.Equal(homed, homedField.ValueKind == JsonValueKind.Null ? null : homedField.GetBoolean());
    }

    private static JsonElement Payload(PrinterObservation observation, string id, string type)
    {
        var component = Assert.Single(Assert.Single(observation.Entities, entity => entity.Id == id).Components,
            component => component.Type == type);
        Assert.Equal(1, component.SchemaVersion);
        using var json = JsonDocument.Parse(component.PayloadJson);
        return json.RootElement.Clone();
    }

    private static void Merge(BambuReports reports, string json) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), ObservedAt));
}
