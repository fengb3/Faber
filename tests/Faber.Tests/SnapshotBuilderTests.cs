using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class SnapshotBuilderTests
{
    [Fact]
    public void CameraIsAContainedComponentWithUnknownReadiness()
    {
        var builder = new SnapshotBuilder("2026-12-13T00:00:00.0000000+00:00");
        builder.Root.AddChild("cameras/4", FaberComponents.Camera,
            new PrinterCamera(null, null, true, null, false, false, "待确认"));
        var result = builder.Build();
        Assert.Equal(new PrinterRelation("printer", "contains", "cameras/4"), Assert.Single(result.Relations));
        var component = Assert.Single(result.Entities.Single(e => e.Id == "cameras/4").Components);
        Assert.Equal("faber.camera", component.Type);
        Assert.Equal(1, component.SchemaVersion);
        using var payload = JsonDocument.Parse(component.PayloadJson);
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("available").ValueKind);
        Assert.False(payload.RootElement.GetProperty("live").GetBoolean());
    }

    private const string ObservedAt = "2026-12-09T08:17:23.1234567+08:00";

    [Fact]
    public void AvailableSectionsAreIndependentAcrossInputsAndSnapshots()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        var original = snapshot.Build();
        Assert.Empty(original.AvailableSections);
        Assert.Equal("partial", original.AvailableSectionsCoverage);

        string[] sections = ["status", "Status", " acme.chamber "];
        snapshot.SetAvailableSections(sections, "complete");
        sections[0] = "external change";
        var first = snapshot.Build();
        Assert.Equal(["status", "Status", " acme.chamber "], first.AvailableSections);
        Assert.Equal("complete", first.AvailableSectionsCoverage);

        first.AvailableSections[1] = "snapshot change";
        Assert.Equal(["status", "Status", " acme.chamber "], snapshot.Build().AvailableSections);
        snapshot.SetAvailableSections([], "complete");
        var empty = snapshot.Build();
        Assert.Empty(empty.AvailableSections);
        Assert.Equal("complete", empty.AvailableSectionsCoverage);
        Assert.Equal("partial", original.AvailableSectionsCoverage);
    }

    [Theory]
    [InlineData(null, "complete")]
    [InlineData(new[] { "" }, "complete")]
    [InlineData(new[] { " " }, "partial")]
    [InlineData(new[] { "status", "status" }, "complete")]
    [InlineData(new[] { "status" }, "unsupported")]
    [InlineData(new[] { "status" }, "Complete")]
    public void RejectsInvalidAvailableSectionsWithoutChangingThePreviousList(string[]? sections, string coverage)
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        snapshot.SetAvailableSections(["status"], "complete");
        Assert.ThrowsAny<ArgumentException>(() => snapshot.SetAvailableSections(sections!, coverage));
        var observation = snapshot.Build();
        Assert.Equal(["status"], observation.AvailableSections);
        Assert.Equal("complete", observation.AvailableSectionsCoverage);
    }

    [Fact]
    public void BuildReturnsStableEntityIdsAndExplicitRelations()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        var nozzle = snapshot.Root.AddChild("left", FaberComponents.Nozzle);
        var feeder = snapshot.Root.AddChild("aux", FaberComponents.Feeder);
        feeder.AddChild("bay", FaberComponents.Slot, new FilamentSlot(false, null));
        feeder.ConnectTo(snapshot.GetEntity("left"), "feeds");
        nozzle.Add(FaberComponents.Temperature, new Temperature(215.5));
        snapshot.SetCoverage("toolheads", "partial");
        snapshot.SetCoverage("feeders", "complete");

        var result = snapshot.Build();
        Assert.Equal(ObservedAt, result.ObservedAt);
        Assert.Contains(new SectionResult("toolheads", "partial"), result.Sections);
        Assert.Contains(new SectionResult("feeders", "complete"), result.Sections);
        Assert.Equal(4, result.Entities.Length);
        Assert.Empty(result.Entities.Single(e => e.Id == "printer").Components);
        Assert.Equal(new PrinterComponent("faber.filament-feeder", 1, "{}"),
            Assert.Single(result.Entities.Single(e => e.Id == "aux").Components));
        Assert.Contains(new PrinterComponent("faber.nozzle", 1, "{}"),
            result.Entities.Single(e => e.Id == "left").Components);
        var slot = Assert.Single(result.Entities.Single(e => e.Id == "bay").Components);
        Assert.Equal("faber.filament-slot", slot.Type);
        using var slotJson = JsonDocument.Parse(slot.PayloadJson);
        Assert.False(slotJson.RootElement.GetProperty("occupied").GetBoolean());
        Assert.Equal(JsonValueKind.Null, slotJson.RootElement.GetProperty("material").ValueKind);
        var temperature = result.Entities.Single(e => e.Id == "left").Components.Single(c => c.Type == "faber.temperature");
        using var temperatureJson = JsonDocument.Parse(temperature.PayloadJson);
        Assert.Equal(215.5, temperatureJson.RootElement.GetProperty("celsius").GetDouble());
        Assert.Equal(4, result.Relations.Length);
        Assert.Contains(new PrinterRelation("printer", "contains", "left"), result.Relations);
        Assert.Contains(new PrinterRelation("printer", "contains", "aux"), result.Relations);
        Assert.Contains(new PrinterRelation("aux", "contains", "bay"), result.Relations);
        Assert.Contains(new PrinterRelation("aux", "feeds", "left"), result.Relations);
    }

    [Fact]
    public void BuildPreservesUnknownComponentVersionsAndStructuredPayloads()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        using var json = JsonDocument.Parse("""{"humidity":47,"unrecognized":[null,{"note":"干燥"}]}""");
        snapshot.Root.Add("acme.chamber", 9, json.RootElement, SnapshotTestJson.Default.JsonElement);
        var component = Assert.Single(Assert.Single(snapshot.Build().Entities).Components);
        Assert.Equal("acme.chamber", component.Type);
        Assert.Equal(9, component.SchemaVersion);
        using var payload = JsonDocument.Parse(component.PayloadJson);
        Assert.True(JsonElement.DeepEquals(json.RootElement, payload.RootElement));
    }

    [Fact]
    public void PrintSummaryRetainsUnknownMeasurementsAndReportedZeroes()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        snapshot.Root.Add(FaberComponents.PrintStatus, new PrintStatus("idle", null, 0, null, null, 0, null, 0));
        var component = Assert.Single(Assert.Single(snapshot.Build().Entities).Components);
        Assert.Equal("faber.print-status", component.Type);
        Assert.Equal(1, component.SchemaVersion);
        using var expected = JsonDocument.Parse("""
            {"state":"idle","jobName":null,"progressPercent":0,"layer":null,"totalLayers":null,"remainingMinutes":0,"nozzleCelsius":null,"bedCelsius":0}
            """);
        using var payload = JsonDocument.Parse(component.PayloadJson);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, payload.RootElement));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    public void AddRejectsNonObjectPayloads(string text)
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        using var json = JsonDocument.Parse(text);
        Assert.Throws<ArgumentException>(() =>
            snapshot.Root.Add("acme.test", 1, json.RootElement, SnapshotTestJson.Default.JsonElement));
        Assert.Empty(Assert.Single(snapshot.Build().Entities).Components);
    }

    [Fact]
    public void EntityCannotRepeatAComponentTypeEvenAtAnotherVersion()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        snapshot.Root.Add(FaberComponents.Toolhead, new Marker());
        Assert.Throws<InvalidOperationException>(() =>
            snapshot.Root.Add("faber.toolhead", 2, new Marker(), ComponentJson.Default.Marker));
        Assert.Equal(1, Assert.Single(Assert.Single(snapshot.Build().Entities).Components).SchemaVersion);
    }

    [Fact]
    public void ChildIdsAreUniqueAcrossParents()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        var first = snapshot.Root.AddChild("first");
        var second = snapshot.Root.AddChild("second");
        first.AddChild("slot");
        Assert.Throws<InvalidOperationException>(() => second.AddChild("slot"));
        Assert.DoesNotContain(new PrinterRelation("second", "contains", "slot"), snapshot.Build().Relations);
    }

    [Fact]
    public void RelationsCannotJoinSeparateSnapshotsEvenWhenIdsMatch()
    {
        var first = new SnapshotBuilder(ObservedAt);
        var second = new SnapshotBuilder(ObservedAt);
        Assert.Throws<InvalidOperationException>(() => first.Root.ConnectTo(second.Root, "feeds"));
        Assert.Empty(first.Build().Relations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ComponentVersionMustBePositive(int version)
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            snapshot.Root.Add("acme.test", version, new Marker(), ComponentJson.Default.Marker));
    }

    [Fact]
    public void UnsupportedIsDistinctFromConfirmedEmptyAndUnknownCoverageIsRejected()
    {
        var snapshot = new SnapshotBuilder(ObservedAt);
        snapshot.SetCoverage("feeders", "complete");
        snapshot.SetCoverage("acme.accessories", "unsupported");
        Assert.Throws<ArgumentException>(() => snapshot.SetCoverage("feeders", "unknown"));
        var result = snapshot.Build();
        Assert.Single(result.Entities);
        Assert.Contains(new SectionResult("feeders", "complete"), result.Sections);
        Assert.Contains(new SectionResult("acme.accessories", "unsupported"), result.Sections);
    }
}

[JsonSerializable(typeof(JsonElement))]
internal sealed partial class SnapshotTestJson : JsonSerializerContext;
