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
