using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Moonraker;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class MoonrakerDriverTests
{
    [Fact]
    public async Task WatchIncludesStatusWithoutClaimingUnsupportedSections()
    {
        using var http = new LoopbackMoonraker();
        var client = new MoonrakerDriver(new CurrentPrinter(http.Host, null));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = client.ReadAsync(new(["status", "temperatures", "errors"]), deadline.Token);
        await http.Reply("""{"result":{"status":{"print_stats":{"state":"printing"},"extruder":{"temperature":215}}}}""", deadline.Token);
        var result = await read;
        Assert.Contains(new SectionResult("status", "complete"), result.Sections);
        Assert.Contains(new SectionResult("temperatures", "unsupported"), result.Sections);
        Assert.Contains(new SectionResult("errors", "unsupported"), result.Sections);
    }

    [Fact]
    public async Task DiscoveryOnlyListsObjects()
    {
        using var http = new LoopbackMoonraker();
        var client = new MoonrakerDriver(new CurrentPrinter(http.Host, null));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = client.ReadAsync(new([]), deadline.Token);
        Assert.False(read.IsCompletedSuccessfully, "Discovery finished before requesting the object list.");
        var request = await http.Reply("""
            {"result":{"objects":["toolhead","extruder","heater_bed","print_stats"]}}
            """, deadline.Token);
        Assert.StartsWith("GET /printer/objects/list ", request[0]);
        Assert.DoesNotContain(request, line => line.StartsWith("X-Api-Key:", StringComparison.OrdinalIgnoreCase));

        var result = await read;
        Assert.Equal(["status", "toolheads"], result.AvailableSections);
        Assert.DoesNotContain("cameras", result.AvailableSections, StringComparer.Ordinal);
        Assert.Equal("complete", result.AvailableSectionsCoverage);
        Assert.Empty(result.Sections);
        Assert.Empty(result.Relations);
        var root = Assert.Single(result.Entities);
        Assert.Equal("printer", root.Id);
        Assert.Empty(root.Components);
    }

    [Fact]
    public async Task CombinedReadDiscoversConfiguredExtrudersAndTakesOneSetOfReadings()
    {
        using var http = new LoopbackMoonraker();
        var client = new MoonrakerDriver(new CurrentPrinter(http.Host, " fake-key "));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = client.ReadAsync(new(["status", "toolheads", "feeders"]), deadline.Token);
        var discovery = await http.Reply("""
            {"result":{"objects":["extruder1","heater_bed","toolhead","extruder","extruder_stepper spare"]}}
            """, deadline.Token);
        Assert.StartsWith("GET /printer/objects/list ", discovery[0]);
        var query = await http.Reply("""
            {"result":{"status":{"toolhead":{"extruder":"extruder1"},"extruder":{"temperature":65.2},
              "extruder1":{"temperature":210.5},"print_stats":{"state":"printing","filename":"part.gcode",
              "info":{"current_layer":3,"total_layer":40}},"display_status":{"progress":0.125}}}}
            """, deadline.Token);
        Assert.StartsWith("GET /printer/objects/query?", query[0]);
        Assert.Contains("extruder1=temperature", query[0]);
        Assert.Contains("toolhead=extruder", query[0]);
        Assert.DoesNotContain("extruder_stepper", query[0]);
        foreach (var lines in new[] { discovery, query })
            Assert.Contains(lines, line => line.Equals("X-Api-Key: fake-key", StringComparison.OrdinalIgnoreCase));

        var snapshot = await read;
        Assert.DoesNotContain(snapshot.Entities.SelectMany(e => e.Components), c => c.PayloadJson.Contains("fake-key"));
        Assert.Contains(new SectionResult("feeders", "unsupported"), snapshot.Sections);
        var attrs = snapshot.Entities.Single(e => e.Id == "printer").Components.Single(c => c.Type == "faber.print-status");
        using var payload = JsonDocument.Parse(attrs.PayloadJson);
        var status = payload.RootElement;
        Assert.Equal(13, status.GetProperty("progressPercent").GetInt32());
        Assert.Equal(3, status.GetProperty("layer").GetInt32());
        Assert.Equal(40, status.GetProperty("totalLayers").GetInt32());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("remainingMinutes").ValueKind);
        Assert.Equal(65.2, status.GetProperty("nozzleCelsius").GetDouble());
        var head = snapshot.Entities.Single(e => e.Components.Any(c => c.Type == "faber.toolhead"));
        var nozzles = snapshot.Entities.Where(e => e.Components.Any(c => c.Type == "faber.nozzle")).ToArray();
        Assert.Equal(2, nozzles.Length);
        var active = nozzles.Single(e => e.Components.Any(c => c.Type == "faber.temperature" && c.PayloadJson.Contains("210.5")));
        Assert.Contains(new PrinterRelation(head.Id, "contains", active.Id), snapshot.Relations);
        Assert.Single(snapshot.Relations, r => r.Kind == "contains" && r.From == head.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("test-api-key")]
    public async Task ServerInfoUsesSelectedPrinterAndOptionalApiKey(string? key)
    {
        using var http = new LoopbackMoonraker();
        var client = new MoonrakerDriver(new CurrentPrinter(http.Host, key));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = client.ReadServerInfoAsync(deadline.Token);
        var request = await http.Reply("""
            {"result":{"klippy_connected":true,"klippy_state":"ready","moonraker_version":"v0.9",
                       "api_version_string":"1.5.0","api_key":"sensitive-test-marker"}}
            """, deadline.Token);
        var info = await read;
        Assert.StartsWith("GET /server/info ", request[0]);
        Assert.Equal(key, request.SingleOrDefault(l => l.StartsWith("X-Api-Key: ", StringComparison.OrdinalIgnoreCase))?[11..]);
        Assert.True(info.KlippyConnected);
        Assert.Equal("ready", info.KlippyState);
        Assert.Equal("v0.9", info.MoonrakerVersion);
        Assert.Equal("1.5.0", info.ApiVersion);
        Assert.DoesNotContain("sensitive-test-marker", info.ToString());
    }

    [Fact]
    public async Task UnsupportedSectionsNeedNeitherNetworkNorCredential()
    {
        var client = new MoonrakerDriver(new CurrentPrinter("127.0.0.1:1", null, AllowCredential: false));
        string[] sections = ["feeders", "temperatures", "fans", "chamber", "lights", "motion", "errors", "cameras", "vendor.unknown"];
        var observation = await client.ReadAsync(new(sections), CancellationToken.None);
        Assert.Equal(sections.Select(section => new SectionResult(section, "unsupported")), observation.Sections);
        Assert.Equal("printer", Assert.Single(observation.Entities).Id);
        Assert.Empty(observation.Relations);
    }

    [Theory]
    [InlineData("p.local", "http://p.local:7125", true)]
    [InlineData("P.LOCAL:7125", "http://p.local:7125/", true)]
    [InlineData("http://p.local", "http://p.local:80/", true)]
    [InlineData("https://p.local", "http://p.local", false)]
    [InlineData("p.local:7126", "p.local", false)]
    public void CredentialScopeUsesNormalizedSchemeHostAndPort(string first, string second, bool same)
    {
        var client = new MoonrakerDriver(new CurrentPrinter("unused", null, AllowCredential: false));
        var a = client.CheckConnection(new(first));
        var b = client.CheckConnection(new(second));
        Assert.Null(a.Error);
        Assert.Null(b.Error);
        Assert.NotNull(a.CredentialEndpoint);
        Assert.Equal(same, a.CredentialEndpoint == b.CredentialEndpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidDiscoveryDoesNotClaimACompleteEmptyInventory(bool discoverSections)
    {
        using var http = new LoopbackMoonraker();
        var client = new MoonrakerDriver(new CurrentPrinter(http.Host, null));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = client.ReadAsync(new(discoverSections ? [] : ["toolheads"]), deadline.Token);
        await http.Reply("""{"result":{}}""", deadline.Token);
        await Assert.ThrowsAsync<IOException>(() => read);
    }

    [Theory]
    [InlineData("""{"error":{"code":503,"message":"disconnected"}}""", true)]
    [InlineData("""{"result":{"status":{"toolhead":{"extruder":"extruder"}}}}""", false)]
    public async Task MissingObjectReadingsArePartialButAnErrorResponseFailsTheRead(string payload, bool failed)
    {
        using var http = new LoopbackMoonraker();
        var client = new MoonrakerDriver(new CurrentPrinter(http.Host, null));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = client.ReadAsync(new(["toolheads"]), deadline.Token);
        await http.Reply("""{"result":{"objects":["toolhead","extruder"]}}""", deadline.Token);
        await http.Reply(payload, deadline.Token);
        if (failed)
        {
            await Assert.ThrowsAsync<IOException>(() => read);
            return;
        }

        var observation = await read;
        Assert.Equal(new SectionResult("toolheads", "partial"), Assert.Single(observation.Sections));
        var nozzle = Assert.Single(observation.Entities, e => e.Components.Any(c => c.Type == "faber.nozzle"));
        Assert.DoesNotContain(nozzle.Components, c => c.Type == "faber.temperature");
    }

    private sealed record CurrentPrinter(string Host, string? ApiKey, bool AllowCredential = true) : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => expectedDriverKey == "moonraker/lan"
            ? new("bench", new(Host))
            : throw new InvalidOperationException("Unexpected driver");
        public string? ReadCredential(string expectedDriverKey) => AllowCredential && expectedDriverKey == "moonraker/lan"
            ? ApiKey
            : throw new InvalidOperationException("Unexpected credential access");
    }

    private sealed class LoopbackMoonraker : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        public LoopbackMoonraker() => listener.Start();
        public string Host => listener.LocalEndpoint.ToString()!;
        public void Dispose() => listener.Dispose();

        public async Task<List<string>> Reply(string json, CancellationToken cancellationToken)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            var lines = new List<string>();
            while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
                lines.Add(line);

            var body = Encoding.UTF8.GetBytes(json);
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, cancellationToken);
            await stream.WriteAsync(body, cancellationToken);
            return lines;
        }
    }
}
