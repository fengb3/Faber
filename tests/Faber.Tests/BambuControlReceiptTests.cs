using System.Buffers;
using System.Text;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuControlReceiptTests
{
    private static readonly BambuControlCommand Command = new("print", "set_ctt", null, string.Empty);

    [Theory]
    [InlineData("""{"print":{"sequence_id":"123","command":"set_ctt","result":"success","result":"fail"}}""")]
    [InlineData("""{"print":{"sequence_id":"123","command":"set_ctt","sub_command":"other","result":"success"}}""")]
    [InlineData("""{"print":{"sequence_id":"123","command":"set_ctt","result":"success"}""")]
    [InlineData("""{"print":{"sequence_id":"123","command":"push_status","hms":[{"code":1}]}}""")]
    [InlineData("""{"print":{"sequence_id":"456","command":"set_ctt","errno":-2}}""")]
    [InlineData("""{"system":{"sequence_id":"123","command":"set_ctt","result":"success"}}""")]
    [InlineData("""{"print":{"command":"set_ctt","errno":-2}}""")]
    [InlineData("""{"print":false}""")]
    public void Ignores_ambiguous_frames_and_replies_to_other_requests(string payload) =>
        Assert.Null(Parse(payload));

    [Fact]
    public void Requires_the_same_subcommand_if_the_request_specifies_one()
    {
        var command = Command with { Subcommand = "target" };
        Assert.Null(Parse("""{"print":{"sequence_id":"123","command":"set_ctt","result":"success"}}""", command));
        Assert.Null(Parse("""{"print":{"sequence_id":"123","command":"set_ctt","sub_command":"other","result":"success"}}""", command));
        const string reply = """{"print":{"sequence_id":"123","command":"set_ctt","sub_command":"target","result":"success"}}""";
        Assert.Equal("accepted", Parse(reply, command)?.Outcome);
    }

    [Theory]
    [InlineData("\"result\":\"SUCCESS\"", "accepted")]
    [InlineData("\"result\":\"fail\"", "rejected")]
    [InlineData("\"errno\":-2", "rejected")]
    [InlineData("\"err_code\":\"172919\"", "rejected")]
    [InlineData("\"errno\":0", "unknown")]
    [InlineData("\"result\":\"pending\"", "unknown")]
    [InlineData("\"result\":\"success\",\"errno\":{}", "unknown")]
    [InlineData("\"result\":\"success\",\"error\":\"denied\"", "unknown")]
    [InlineData("\"result\":\"success\",\"err_code\":-4", "unknown")]
    [InlineData("\"result\":1,\"param\":true", "unknown")]
    public void Accepts_only_explicit_unambiguous_confirmation(string fields, string outcome)
    {
        var result = Parse($$$"""{"print":{"sequence_id":123,"command":"set_ctt",{{{fields}}}}}""");
        Assert.Equal(outcome, result?.Outcome);
    }

    [Fact]
    public void Recognizes_the_X2D_fan_reply_without_a_result_and_keeps_its_fields()
    {
        var receipt = FanReceipt(""" "errno":0,"reason":"" """);
        Assert.NotNull(receipt);
        Assert.Equal("accepted", receipt.Outcome);
        Assert.NotNull(receipt.Fields);
        Assert.Equal([new ControlField("errno", "0"), new ControlField("reason", "")], receipt.Fields);
    }

    [Theory]
    [InlineData(""" "errno":0 """)]
    [InlineData(""" "errno":0,"reason":"not available" """)]
    [InlineData(""" "errno":0,"reason":"","result":"pending" """)]
    [InlineData(""" "errno":0,"reason":"","result":null """)]
    [InlineData(""" "errno":0,"reason":"","error":"denied" """)]
    [InlineData(""" "errno":0,"reason":"","err_code":-4 """)]
    [InlineData(""" "errno":0,"reason":"","err_msg":"unavailable" """)]
    public void Does_not_accept_incomplete_or_conflicting_fan_receipts(string fields) =>
        Assert.NotEqual("accepted", FanReceipt(fields)?.Outcome, StringComparer.Ordinal);

    [Theory]
    [InlineData(10, 30)]
    [InlineData(2, 0)]
    public void Does_not_accept_fan_acknowledgments_for_another_fan_or_setting(int index, int speed) =>
        Assert.Equal("unknown", FanReceipt(""" "errno":0,"reason":"" """, index, speed)?.Outcome);

    [Theory]
    [InlineData("xyz_ctrl")]
    [InlineData("set_bed_temp")]
    [InlineData("set_nozzle_temp")]
    [InlineData("set_airduct")]
    [InlineData("set_ctt")]
    public void Fan_success_evidence_does_not_apply_to_other_commands(string command)
    {
        var receipt = Parse($$$"""
            {"print":{"command":"{{{command}}}","sequence_id":"123","errno":0,"reason":"","is_from_mqtt":true}}
            """, Command with { Command = command });
        Assert.Equal("unknown", receipt?.Outcome);
    }

    private static PrinterControlResult? FanReceipt(string fields, int index = 2, int speed = 30)
    {
        var command = BambuControlCommands.Create(new("set", "fans/left", "speedPercent", "30"), "123", new BambuReports("20P"));
        return Parse($$$"""
            {"print":{"command":"set_fan","sequence_id":"123","is_from_mqtt":true,
            "fan_index":{{{index}}},"speed":{{{speed}}},{{{fields}}}}}
            """, command);
    }

    [Fact]
    public void Keeps_device_text_and_code_field_names_but_never_returns_access_codes()
    {
        var result = Parse("""
            {"print":{"sequence_id":123,"command":"set_ctt","result":"FAIL","errno":-2,"err_code":900,
            "reason":"无法切换","err_msg":"access=secret","access_code":"secret"}}
            """);
        Assert.NotNull(result);
        Assert.Equal("rejected", result.Outcome);
        Assert.Equal("printer", result.Source);
        Assert.Equal("set_ctt", result.Command);
        Assert.Contains(new ControlField("errno", "-2"), result.Fields!);
        Assert.Contains(new ControlField("err_code", "900"), result.Fields!);
        Assert.Contains(new ControlField("reason", "无法切换"), result.Fields!);
        Assert.DoesNotContain(result.Fields!, field => field.Name == "access_code" || field.Value.Contains("secret", StringComparison.Ordinal));
    }

    private static PrinterControlResult? Parse(string payload, BambuControlCommand? command = null) =>
        BambuControlReceipt.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload)), command ?? Command, "123", "secret");
}
