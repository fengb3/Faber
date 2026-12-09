using Faber.Sdk;

namespace Faber.Tests;

public sealed class ObservationValidationTests
{
    private static PrinterObservation Valid() => new(DateTimeOffset.UnixEpoch.ToString("O"),
        [new("feeders", "unsupported")], [new("printer", [])], []);

    [Fact]
    public void TemperatureOverflowFailsBeforeTheFleetIsWritten()
    {
        var observation = Valid() with { Entities = [new("printer", [
            new("faber.print-status", 1, """{"bedCelsius":1e999}""")])] };
        Assert.Throws<InvalidOperationException>(() => ObservationOutput.Status(
            new(Guid.NewGuid(), "bench", "sample", "lan", "loopback", null), observation));
    }

    [Fact]
    public void RejectsDanglingLinksAndMissingCoverage()
    {
        var observation = Valid();
        Assert.Throws<InvalidOperationException>(() => ObservationValidation.Check(
            observation with { Relations = [new("printer", "contains", "ghost")] }, ["feeders"]));
        Assert.Throws<InvalidOperationException>(() => ObservationValidation.Check(observation, ["toolheads"]));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    public void RejectsMalformedComponentWithoutEchoingItsContents(string payload)
    {
        var observation = Valid() with { Entities = [new("printer", [new("acme.private", 2, payload)])] };
        var error = Assert.Throws<InvalidOperationException>(() => ObservationValidation.Check(observation, ["feeders"]));
        Assert.Equal("驱动返回了无效的组件快照。", error.Message);
    }
}
