using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuErrorsTests
{
    private const uint AttrA = 0xF1020304;
    private const uint AttrB = 0xF1020504;
    private const uint Code = 0xFEEDABCD;
    private static readonly DateTimeOffset First = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Only_valid_HMS_replacements_confirm_which_alerts_cleared()
    {
        var reports = new BambuReports();
        Merge(reports, $$$"""{"print":{"msg":0,"hms":[{"attr":{{{AttrA}}},"code":{{{Code}}}},{"attr":{{{AttrB}}},"code":{{{Code}}}}]}}""", First);

        var source = Source(reports, "hms");
        AssertSource(source, "complete", "active", First);
        var active = source.GetProperty("active");
        Assert.Equal(2, active.GetArrayLength());
        AssertDecodedAlert(active[0]);
        Assert.Empty(source.GetProperty("cleared").EnumerateArray());

        Merge(reports, """{"print":{"msg":1,"print_error":7}}""", First.AddSeconds(1));
        source = Source(reports, "hms");
        var sourceObservedAt = source.GetProperty("observedAt").GetDateTimeOffset();
        Assert.Equal(First, sourceObservedAt);
        Assert.Equal(2, source.GetProperty("active").GetArrayLength());

        Merge(reports, $$$"""{"print":{"msg":1,"hms":[{"attr":{{{AttrA}}},"code":{{{Code}}}},{"attr":{{{AttrB}}}}]}}""", First.AddSeconds(2));
        source = Source(reports, "hms");
        AssertSource(source, "partial", "active", First.AddSeconds(2));
        Assert.Equal(AttrA, Assert.Single(source.GetProperty("active").EnumerateArray()).GetProperty("attr").GetUInt32());
        Assert.Empty(source.GetProperty("cleared").EnumerateArray());

        Merge(reports, $$$"""{"print":{"msg":1,"hms":[{"attr":{{{AttrA}}},"code":{{{Code}}}}]}}""", First.AddSeconds(3));
        source = Source(reports, "hms");
        AssertSource(source, "complete", "active", First.AddSeconds(3));
        Assert.Equal(AttrA, Assert.Single(source.GetProperty("active").EnumerateArray()).GetProperty("attr").GetUInt32());
        var cleared = Assert.Single(source.GetProperty("cleared").EnumerateArray());
        Assert.Equal(AttrB, cleared.GetProperty("attr").GetUInt32());
        Assert.Equal(First.AddSeconds(3), cleared.GetProperty("clearedObservedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("clearedAt").ValueKind);

        Merge(reports, """{"print":{"msg":1,"hms":[]}}""", First.AddSeconds(4));
        source = Source(reports, "hms");
        AssertSource(source, "complete", "clear", First.AddSeconds(4));
        Assert.Empty(source.GetProperty("active").EnumerateArray());
        Assert.Equal(2, source.GetProperty("cleared").GetArrayLength());

        Merge(reports, $$$"""{"print":{"msg":1,"hms":[{"attr":{{{AttrB}}},"code":{{{Code}}}}]}}""", First.AddSeconds(5));
        source = Source(reports, "hms");
        AssertSource(source, "complete", "active", First.AddSeconds(5));
        Assert.Equal(AttrA, Assert.Single(source.GetProperty("cleared").EnumerateArray()).GetProperty("attr").GetUInt32());
        Assert.Equal(AttrB, Assert.Single(source.GetProperty("active").EnumerateArray()).GetProperty("attr").GetUInt32());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""[{"attr":1,"code":-1},{"attr":4294967296,"code":0}]""")]
    [InlineData("""[{"attr":1,"code":"0"}]""")]
    public void Bad_HMS_table_cannot_confirm_clearance(string table)
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"hms":[{"attr":1,"code":2}]}}""", First);
        Merge(reports, $$$"""{"print":{"msg":1,"hms":{{{table}}}}}""", First.AddSeconds(1));

        AssertUnknown(Source(reports, "hms"));
        Merge(reports, """{"print":{"msg":1,"hms":[]}}""", First.AddSeconds(2));
        var source = Source(reports, "hms");
        AssertSource(source, "complete", "clear", First.AddSeconds(2));
        Assert.Equal(2, Assert.Single(source.GetProperty("cleared").EnumerateArray()).GetProperty("code").GetInt32());
    }

    [Fact]
    public void Full_report_missing_a_source_drops_its_clearance_baseline()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"print_error":5,"hms":[{"attr":1,"code":2}]}}""", First);
        Merge(reports, """{"print":{"msg":0,"mc_print_error_code":0}}""", First.AddSeconds(1));

        AssertUnknown(Source(reports, "hms"));
        AssertUnknown(Source(reports, "print_error"));
        Merge(reports, """{"print":{"msg":1,"print_error":0,"hms":[]}}""", First.AddSeconds(2));
        AssertSource(Source(reports, "hms"), "complete", "clear", First.AddSeconds(2));
        Assert.Empty(Source(reports, "hms").GetProperty("cleared").EnumerateArray());
        Assert.Empty(Source(reports, "print_error").GetProperty("cleared").EnumerateArray());
    }

    [Fact]
    public void Print_errors_track_signed_codes_and_time_independently()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"print_error":-2147483648,"mc_print_error_code":2147483647,"hms":[]}}""", First);

        Assert.Equal("complete", Assert.Single(reports.Observe(["errors"]).Sections).Coverage);
        var printError = Source(reports, "print_error");
        AssertSource(printError, "complete", "active", First);
        Assert.Equal(int.MinValue, Assert.Single(printError.GetProperty("active").EnumerateArray()).GetProperty("code").GetInt32());

        Merge(reports, """{"print":{"msg":1,"print_error":0}}""", First.AddSeconds(1));
        printError = Source(reports, "print_error");
        AssertSource(printError, "complete", "clear", First.AddSeconds(1));
        Assert.Empty(printError.GetProperty("active").EnumerateArray());
        var cleared = Assert.Single(printError.GetProperty("cleared").EnumerateArray());
        Assert.Equal(int.MinValue, cleared.GetProperty("code").GetInt32());
        Assert.Equal(First.AddSeconds(1), cleared.GetProperty("clearedObservedAt").GetDateTimeOffset());
        var controllerError = Source(reports, "mc_print_error_code");
        AssertSource(controllerError, "complete", "active", First);
        Assert.Equal(int.MaxValue, Assert.Single(controllerError.GetProperty("active").EnumerateArray()).GetProperty("code").GetInt32());

        Merge(reports, """{"print":{"msg":1,"mc_print_error_code":2147483648}}""", First.AddSeconds(2));
        AssertUnknown(Source(reports, "mc_print_error_code"));
        Assert.Equal("partial", Assert.Single(reports.Observe(["errors"]).Sections).Coverage);
        AssertSource(Source(reports, "print_error"), "complete", "clear", First.AddSeconds(1));
        AssertSource(Source(reports, "hms"), "complete", "clear", First);
    }

    [Fact]
    public void Failed_state_has_no_error_baseline_in_a_new_connection()
    {
        var firstConnection = new BambuReports();
        Merge(firstConnection, """{"print":{"msg":1,"print_error":-3,"hms":[{"attr":1,"code":2}]}}""", First);
        AssertSource(Source(firstConnection, "print_error"), "complete", "active", First);

        var nextConnection = new BambuReports();
        Merge(nextConnection, """{"print":{"msg":1,"gcode_state":"FAILED"}}""", First.AddSeconds(1));
        Assert.Equal("partial", Assert.Single(nextConnection.Observe(["errors"]).Sections).Coverage);
        foreach (string name in new[] { "print_error", "mc_print_error_code", "hms" })
            AssertUnknown(Source(nextConnection, name));

        Merge(nextConnection, """{"print":{"msg":1,"print_error":0,"hms":[]}}""", First.AddSeconds(2));
        Assert.Empty(Source(nextConnection, "print_error").GetProperty("cleared").EnumerateArray());
        Assert.Empty(Source(nextConnection, "hms").GetProperty("cleared").EnumerateArray());
    }

    private static void AssertDecodedAlert(JsonElement alert)
    {
        Assert.Equal(Code, alert.GetProperty("code").GetUInt32());
        Assert.Equal(AttrA, alert.GetProperty("attr").GetUInt32());
        Assert.Equal(0xF1, alert.GetProperty("module").GetInt32());
        Assert.Equal(2, alert.GetProperty("moduleNumber").GetInt32());
        Assert.Equal(3, alert.GetProperty("part").GetInt32());
        Assert.Equal(0xFEED, alert.GetProperty("level").GetInt32());
        Assert.Equal(0xABCD, alert.GetProperty("messageCode").GetInt32());
        Assert.Equal(JsonValueKind.Null, alert.GetProperty("occurredAt").ValueKind);
    }

    internal static JsonElement Source(PrinterObservation observation, string name)
    {
        var root = Assert.Single(observation.Entities);
        Assert.Equal("printer", root.Id);
        var component = Assert.Single(root.Components);
        Assert.Equal("bambu.errors", component.Type);
        Assert.Equal(1, component.SchemaVersion);
        using var document = JsonDocument.Parse(component.PayloadJson);
        var sources = document.RootElement.GetProperty("sources");
        Assert.Equal(3, sources.GetArrayLength());
        return Assert.Single(sources.EnumerateArray(), source => source.GetProperty("source").GetString() == name).Clone();
    }

    private static JsonElement Source(BambuReports reports, string name) => Source(reports.Observe(["errors"]), name);

    private static void AssertUnknown(JsonElement source)
    {
        AssertSource(source, "partial", "unknown", null);
        Assert.Equal(JsonValueKind.Null, source.GetProperty("active").ValueKind);
        Assert.Empty(source.GetProperty("cleared").EnumerateArray());
    }

    private static void AssertSource(JsonElement source, string coverage, string state, DateTimeOffset? observedAt)
    {
        Assert.Equal(coverage, source.GetProperty("coverage").GetString());
        Assert.Equal(state, source.GetProperty("state").GetString());
        var field = source.GetProperty("observedAt");
        if (observedAt is null)
            Assert.Equal(JsonValueKind.Null, field.ValueKind);
        else
            Assert.Equal(observedAt, field.GetDateTimeOffset());
    }

    private static void Merge(BambuReports reports, string json, DateTimeOffset observedAt) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), observedAt));
}
