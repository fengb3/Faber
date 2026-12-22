using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;

namespace Faber.Tests;

public sealed class PartReadingsTests
{
    private const string Full = """
        {"print":{"msg":0,"printer_type":"N6","gcode_state":"IDLE","bed_temper":36,"bed_target_temper":55,
        "device":{"airduct":{"parts":[{"id":16,"state":12},{"id":32,"state":286},{"id":160,"state":50},{"id":48,"state":0}]}},
        "ams":{"ams_exist_bits":"1","tray_exist_bits":"1","ams":[{"id":"0","tray":[
        {"id":"0","tray_type":"PETG","tray_color":"FFAABBFF"},{"id":"1"}]}]},
        "ipcam":{"support_liveview_cams":[5,4],"current_liveview":4,"ipcam_dev":"1",
        "rtsp_url":"rtsps://private:secret@other.invalid:322/path"},
        "lights_report":[{"node":"chamber_light","mode":"on"}]}}
        """;

    [Fact]
    public void Probe_reuses_inspect_ids_and_exposes_only_safe_readings()
    {
        var groups = Project(Full);
        Assert.Equal(5, groups.Count);
        Assert.Equal(55, Values(groups, "temperature", "bed").GetProperty("targetCelsius").GetInt32());
        Assert.Equal(12, Values(groups, "fans", "fans/part").GetProperty("speedPercent").GetInt32());
        Assert.True(Values(groups, "cameras", "cameras/4").GetProperty("current").GetBoolean());
        Assert.False(Values(groups, "cameras", "cameras/5").GetProperty("live").GetBoolean());
        Assert.DoesNotContain("rtsps", groups["cameras"].GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("controls", groups["fans"].GetRawText(), StringComparison.Ordinal);
        var slot = Values(groups, "feeders", "ams-0/slot-0");
        Assert.True(slot.GetProperty("occupied").GetBoolean());
        Assert.Equal("PETG", slot.GetProperty("material").GetString());
        Assert.Equal("FFAABBFF", slot.GetProperty("color").GetString());
        Assert.False(Values(groups, "feeders", "ams-0/slot-1").GetProperty("occupied").GetBoolean());
        var unknown = Project("""
            {"print":{"msg":1,"gcode_state":"IDLE","ams":{"ams":[{"id":"0","tray":[{"id":"0"}]}]}}}
            """);
        Assert.Equal(JsonValueKind.Null, Values(unknown, "feeders", "ams-0/slot-0").GetProperty("occupied").ValueKind);
        Assert.Throws<InvalidOperationException>(() => Project(Full.Replace("PETG", "secret", StringComparison.Ordinal)));
    }

    [Fact]
    public void Replay_dual_nozzles_and_feeders_keeps_inspect_identity_and_occupancy()
    {
        var groups = Project(BambuComponentsTests.DualAms);
        Assert.Equal(220, Values(groups, "temperature", "nozzle-0").GetProperty("celsius").GetInt32());
        Assert.Equal(159, Values(groups, "temperature", "nozzle-1").GetProperty("celsius").GetInt32());
        var items = groups["feeders"].GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Count(i => i.GetProperty("type").GetString() == "faber.filament-feeder"));
        foreach (var slot in items.Where(i => i.GetProperty("type").GetString() == "faber.filament-slot"))
            Assert.Equal(slot.GetProperty("id").GetString()!.Split('/')[0], slot.GetProperty("parentId").GetString());
        Assert.False(Values(groups, "feeders", "ams-0/slot-1").GetProperty("occupied").GetBoolean());
    }

    [Fact]
    public void Feeder_parent_comes_from_the_driver_relation_even_with_unrelated_ids()
    {
        var builder = new SnapshotBuilder("2026-12-22T00:00:00Z");
        builder.SetCoverage("feeders", "partial");
        var feeder = builder.Root.AddChild("unit-a", FaberComponents.Feeder);
        feeder.AddChild("tray-b", FaberComponents.Slot, new FilamentSlot(null, null));
        var groups = PartReadings.Project(builder.Build(), _ => false);
        var slot = groups["feeders"].GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == "tray-b");
        Assert.Equal("unit-a", slot.GetProperty("parentId").GetString());
    }

    [Fact]
    public async Task Light_delta_replaces_only_lights_and_preserves_the_other_four_topics_for_late_subscribers()
    {
        RegisteredPrinter printer = new(Guid.NewGuid(), "test", "bambu", "lan", "127.0.0.1", "20P000000000001");
        var clock = new TestClock();
        var hub = new StateHub(() => [printer], clock);
        var all = PartReadings.Keys.Select(k => "printer." + k).ToArray();
        var client = Subscribe(hub, all);
        var camera = Subscribe(hub, ["printer.cameras"]);

        async Task SampleAsync(string report)
        {
            clock.Advance(2);
            var sample = new ProbeResult(new(DateTime.UtcNow, 0, null, null, null), null, Parts: Project(report));
            hub.Poll((_, _) => Task.FromResult(sample), CancellationToken.None);
            await hub.DrainAsync();
        }

        await SampleAsync(Full);
        var first = Next(client, "snapshot");
        Assert.Equal(5, first.Count);
        Assert.Equal("cameras", Assert.Single(Next(camera, "snapshot")).Key);
        await SampleAsync(Full);
        await SampleAsync("""{"print":{"msg":1,"gcode_state":"IDLE"}}""");
        Assert.False(client.Queue.Reader.TryPeek(out _));
        await SampleAsync("""
            {"print":{"msg":1,"gcode_state":"IDLE","lights_report":[{"node":"chamber_light","mode":"off"}]}}
            """);
        var update = Assert.Single(Next(client, "update"));
        Assert.Equal("lights", update.Key);
        Assert.Contains("off", update.Value!.Value.GetRawText(), StringComparison.Ordinal);
        Assert.False(camera.Queue.Reader.TryPeek(out _));
        var late = Next(Subscribe(hub, all), "snapshot");
        foreach (string name in new[] { "temperature", "fans", "feeders", "cameras" })
            Assert.True(JsonElement.DeepEquals(first[name]!.Value.GetProperty("items"), late[name]!.Value.GetProperty("items")));
    }

    [Fact]
    public void Only_permitted_operations_receive_relative_urls_and_missing_stream_capabilities_are_disabled()
    {
        var printer = Guid.NewGuid();
        var reports = new BambuReports("20P000000000001") { IncludeJob = true };
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(Full)), DateTimeOffset.UtcNow));
        var observation = reports.ObserveProbe();
        var parts = PartReadings.Project(observation, _ => false, printer);
        var camera = Values(parts, "cameras", "cameras/4");
        Assert.Equal($"/api/v1/printers/{printer}/cameras/4/live", camera.GetProperty("liveUrl").GetString());
        Assert.Equal($"/api/v1/printers/{printer}/cameras/4/snapshot", camera.GetProperty("snapshotUrl").GetString());
        Assert.False(Values(parts, "cameras", "cameras/5").TryGetProperty("liveUrl", out _));
        var without = PartReadings.Project(CameraPipeline.DisableUnavailableOperations(observation), _ => false, printer);
        Assert.False(Values(without, "cameras", "cameras/4").TryGetProperty("snapshotUrl", out _));
    }

    private static Dictionary<string, JsonElement> Project(string json)
    {
        var reports = new BambuReports("20P000000000001") { IncludeJob = true };
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), DateTimeOffset.UtcNow));
        return PartReadings.Project(reports.ObserveProbe(), s => s.Contains("secret", StringComparison.Ordinal));
    }

    private static JsonElement Values(Dictionary<string, JsonElement> groups, string key, string id) =>
        groups[key].GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id).GetProperty("values");

    private static Subscriber Subscribe(StateHub hub, string[] topics)
    {
        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "parts", Topics: topics));
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        Assert.Equal("subscribed", frame.Type);
        return client;
    }

    private static Dictionary<string, JsonElement?> Next(Subscriber client, string type)
    {
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        Assert.Equal(type, frame.Type);
        return frame.Data!;
    }
}
