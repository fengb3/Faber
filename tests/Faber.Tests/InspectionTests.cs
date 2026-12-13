using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Printer scope output")]
public sealed class InspectionTests : IDisposable
{
    private const string ObservedAt = "2026-01-01T00:00:00.0000000+00:00";
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-inspect-");

    [Theory]
    [InlineData("json")]
    [InlineData("markdown")]
    public async Task DiscoveryOmitsDetails(string format)
    {
        var driver = new InspectionDriver();
        string output = await Inspect(driver, "--output", format);
        var request = Assert.Single(driver.Requests);
        Assert.Empty(request.Sections);

        if (format == "markdown")
        {
            Assert.StartsWith("```json\n", output);
            Assert.EndsWith("\n```", output);
            output = output[8..^4];
        }

        using var actual = JsonDocument.Parse(output);
        using var expected = JsonDocument.Parse($$$"""
            {"observedAt":"{{{ObservedAt}}}","availableSections":["status","acme.chamber"],"availableSectionsCoverage":"complete"}
            """);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), output);
    }

    [Fact]
    public async Task ExplicitSectionPreservesUnknownComponents()
    {
        var driver = new InspectionDriver();
        string output = await Inspect(driver, "--section", "acme.chamber", "--output", "json");
        var request = Assert.Single(driver.Requests);
        Assert.Equal(["acme.chamber"], request.Sections);

        using var actual = JsonDocument.Parse(output);
        using var expected = JsonDocument.Parse($$$"""
            {
              "observedAt":"{{{ObservedAt}}}",
              "sections":[{"section":"acme.chamber","coverage":"complete"}],
              "entities":[{"id":"printer","components":[]},{"id":"chamber","components":[
                {"type":"acme.chamber","schemaVersion":9,"payload":{"humidity":47,"unrecognized":[null,{"note":"干燥"}]}}
              ]}],
              "relations":[{"from":"printer","kind":"contains","to":"chamber"}]
            }
            """);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), output);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("unsupported")]
    public async Task Camera_queries_preserve_the_reason_for_an_empty_inventory(string coverage)
    {
        var driver = new InspectionDriver(coverage);
        string output = await Inspect(driver, "--output", "json");
        var discovery = JsonSerializer.Deserialize(output, ObservationJson.Default.SectionDiscovery)!;
        Assert.DoesNotContain("cameras", discovery.AvailableSections, StringComparer.Ordinal);
        Assert.Equal(coverage == "partial" ? "partial" : "complete", discovery.AvailableSectionsCoverage);

        output = await Inspect(driver, "--section", "cameras", "--output", "json");
        var details = JsonSerializer.Deserialize(output, ObservationJson.Default.Inspection)!;
        Assert.Equal(new SectionResult("cameras", coverage), Assert.Single(details.Sections));
        var root = Assert.Single(details.Entities);
        Assert.Equal("printer", root.Id);
        Assert.Empty(root.Components);
        Assert.Empty(details.Relations);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("markdown")]
    public async Task Read_only_drivers_can_list_a_disabled_camera_and_return_its_details(string format)
    {
        var driver = new InspectionDriver("complete", hasCamera: true);
        string discovery = await Inspect(driver, "--output", format);
        Assert.Contains("\"cameras\"", discovery);
        Assert.DoesNotContain("cameras/4", discovery);
        Assert.DoesNotContain("entities", discovery);

        string output = await Inspect(driver, "--section", "cameras", "--output", format);
        if (format == "markdown")
        {
            Assert.StartsWith("```json\n", output);
            Assert.EndsWith("\n```", output);
            output = output[8..^4];
        }

        var details = JsonSerializer.Deserialize(output, ObservationJson.Default.Inspection)!;
        Assert.Equal(new SectionResult("cameras", "complete"), Assert.Single(details.Sections));
        Assert.Equal(new PrinterRelation("printer", "contains", "cameras/4"), Assert.Single(details.Relations));
        Assert.Equal(2, details.Entities.Length);
        Assert.Empty(Assert.Single(details.Entities, entity => entity.Id == "printer").Components);
        var lens = Assert.Single(details.Entities, entity => entity.Id == "cameras/4");
        var component = Assert.Single(lens.Components);
        Assert.Equal("faber.camera", component.Type);
        Assert.Equal(1, component.SchemaVersion);
        var camera = component.Payload.Deserialize(ComponentJson.Default.PrinterCamera)!;
        Assert.False(camera.Snapshot);
        Assert.False(camera.Live);
        Assert.Equal("局域网实况已关闭。", camera.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyStreamDriversCanAdvertiseAnEnabledCamera(bool withStream)
    {
        var driver = new InspectionDriver("partial", hasCamera: true, enabled: true, withStream: withStream);
        string output = await Inspect(driver, "--section", "cameras");
        var details = JsonSerializer.Deserialize(output, ObservationJson.Default.Inspection)!;
        Assert.Equal(new SectionResult("cameras", "partial"), Assert.Single(details.Sections));
        var lens = Assert.Single(details.Entities, entity => entity.Id == "cameras/4");
        var payload = Assert.Single(lens.Components).Payload;
        Assert.Equal(withStream, payload.GetProperty("snapshot").GetBoolean());
        Assert.False(payload.GetProperty("live").GetBoolean());
        Assert.Equal(7, payload.GetProperty("extension")[0].GetInt32());
        string? reason = payload.GetProperty("reason").GetString();
        Assert.Contains("实况已关闭", reason);
        if (withStream)
            Assert.DoesNotContain("更新驱动", reason);
        else
            Assert.Contains("更新驱动", reason);

        var second = Assert.Single(details.Entities, entity => entity.Id == "cameras/5");
        var secondPayload = Assert.Single(second.Components).Payload;
        Assert.Equal(withStream, secondPayload.GetProperty("live").GetBoolean());
        Assert.False(secondPayload.TryGetProperty("snapshot", out _));
        if (!withStream)
            Assert.Contains("更新驱动", secondPayload.GetProperty("reason").GetString());
    }

    public void Dispose() => home.Delete(recursive: true);

    private async Task<string> Inspect(InspectionDriver driver, params string[] options)
    {
        const string key = "acme/lan";
        string? previousHome = Environment.GetEnvironmentVariable("FABER_HOME");
        var previousOutput = Console.Out;
        using var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("FABER_HOME", home.FullName);
            var registry = new PrinterRegistry(ManagedDrivers.Create((key, driver)));
            if (driver.Requests.Count == 0)
                registry.Add("bench", "acme", "lan", "loopback", null);
            var builder = CliApplication.CreateBuilder();
            builder.Services.AddSingleton(registry);
            builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { key }));
            builder.Services.AddKeyedSingleton<IPrinterDriver>(key, driver);
            if (driver.WithStream)
                builder.Services.AddKeyedSingleton<IPrinterCameraStreamDriver>(key, driver);
            await using var app = PrinterApplication.Build(builder);
            Console.SetOut(output);
            Assert.Equal(0, await app.RunAsync(["printer", "inspect", "--printerName", "bench", .. options]));
            return output.ToString().Trim();
        }
        finally
        {
            Console.SetOut(previousOutput);
            Environment.SetEnvironmentVariable("FABER_HOME", previousHome);
        }
    }

    private sealed class InspectionDriver(string? cameraCoverage = null, bool hasCamera = false,
        bool enabled = false, bool withStream = false) : IPrinterDriver, IPrinterCameraStreamDriver
    {
        public bool WithStream => withStream;
        public Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token) => throw new NotSupportedException();
        public Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token) => throw new NotSupportedException();
        public List<PrinterReadRequest> Requests { get; } = [];
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);

        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var snapshot = new SnapshotBuilder(ObservedAt);
            if (cameraCoverage is not null)
            {
                if (request.Sections.Length == 0)
                    snapshot.SetAvailableSections(hasCamera ? ["status", "cameras"] : ["status"],
                        cameraCoverage == "partial" ? "partial" : "complete");
                else if (request.Sections is ["cameras"])
                {
                    snapshot.SetCoverage("cameras", cameraCoverage);
                    if (enabled)
                    {
                        using var lens = JsonDocument.Parse(
                            """{"snapshot":true,"live":false,"reason":"实况已关闭","extension":[7]}""");
                        snapshot.Root.AddChild("cameras/4").Add("faber.camera", 1, lens.RootElement, SnapshotTestJson.Default.JsonElement);
                        using var second = JsonDocument.Parse("""{"live":true}""");
                        snapshot.Root.AddChild("cameras/5").Add("faber.camera", 1, second.RootElement, SnapshotTestJson.Default.JsonElement);
                    }
                    else if (hasCamera)
                        snapshot.Root.AddChild("cameras/4", FaberComponents.Camera,
                            new PrinterCamera(null, null, true, false, false, false, "局域网实况已关闭。"));
                }

                return Task.FromResult(snapshot.Build());
            }

            snapshot.SetAvailableSections(["status", "acme.chamber"], "complete");
            foreach (string section in request.Sections)
                snapshot.SetCoverage(section, "complete");

            using var payload = JsonDocument.Parse("""{"humidity":47,"unrecognized":[null,{"note":"干燥"}]}""");
            snapshot.Root.AddChild("chamber").Add("acme.chamber", 9, payload.RootElement, SnapshotTestJson.Default.JsonElement);
            return Task.FromResult(snapshot.Build());
        }
    }
}
