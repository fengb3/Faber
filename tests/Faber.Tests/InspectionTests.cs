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
            registry.Add("bench", "acme", "lan", "loopback", null);
            var builder = CliApplication.CreateBuilder();
            builder.Services.AddSingleton(registry);
            builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { key }));
            builder.Services.AddKeyedSingleton<IPrinterDriver>(key, driver);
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

    private sealed class InspectionDriver : IPrinterDriver
    {
        public List<PrinterReadRequest> Requests { get; } = [];
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);

        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var snapshot = new SnapshotBuilder(ObservedAt);
            snapshot.SetAvailableSections(["status", "acme.chamber"], "complete");
            foreach (string section in request.Sections)
                snapshot.SetCoverage(section, "complete");

            using var payload = JsonDocument.Parse("""{"humidity":47,"unrecognized":[null,{"note":"干燥"}]}""");
            snapshot.Root.AddChild("chamber").Add("acme.chamber", 9, payload.RootElement, SnapshotTestJson.Default.JsonElement);
            return Task.FromResult(snapshot.Build());
        }
    }
}
