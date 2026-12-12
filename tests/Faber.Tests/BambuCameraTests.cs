using System.Buffers;
using System.Text;
using System.Text.Json;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuCameraTests
{
    private const string Ready = """
        {"support_liveview_cams":[5,4,4],"current_liveview":4,"ipcam_dev":"1",
         "rtsp_url":"rtsps://private:secret@other.invalid:322/path"}
        """;

    [Fact]
    public void Only_the_current_camera_can_stream_and_raw_protocol_data_stays_private()
    {
        var reports = Read(Ready);
        var discovery = reports.Observe([]);
        Assert.Equal(["status", "cameras"], discovery.AvailableSections);
        Assert.Empty(Assert.Single(discovery.Entities).Components);
        Assert.Empty(discovery.Relations);

        var observation = reports.Observe(["cameras"]);
        Assert.Equal("complete", Assert.Single(observation.Sections).Coverage);
        Assert.Equal(3, observation.Entities.Length);
        Assert.Empty(Assert.Single(observation.Entities, entity => entity.Id == "printer").Components);
        Assert.Equal(2, observation.Relations.Length);
        Assert.Equal(new PrinterCamera(null, null, true, true, true, true, null), Camera(observation, "cameras/4"));
        var other = Camera(observation, "cameras/5");
        Assert.False(other.Current);
        Assert.False(other.Snapshot);
        Assert.False(other.Live);
        Assert.Contains("选中", other.Reason);
    }

    [Theory]
    [InlineData("""{"support_liveview_cams":[4]}""")]
    [InlineData("""{"support_liveview_cams":[4],"current_liveview":-1}""")]
    [InlineData("""{"support_liveview_cams":[4],"current_liveview":"4"}""")]
    [InlineData("""{"support_liveview_cams":[4],"current_liveview":5}""")]
    [InlineData("""{"support_liveview_cams":[4,-1],"current_liveview":4}""")]
    [InlineData("""{"support_liveview_cams":[4,null],"current_liveview":4}""")]
    public void Numbered_cameras_cannot_stream_with_ambiguous_or_inconsistent_identity(string ipcam)
    {
        var reports = Read(ipcam);
        Change(reports, """{"liveview":{"local":"rtsps"}}""");
        var observation = reports.Observe(["cameras"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        Assert.DoesNotContain(observation.Entities, entity => entity.Id == "cameras/default");
        Assert.Contains(observation.Entities, entity => entity.Id == "cameras/4");
        foreach (var lens in observation.Entities.Where(entity => entity.Id != "printer"))
        {
            var camera = Camera(observation, lens.Id);
            Assert.False(camera.Live);
            Assert.False(camera.Snapshot);
            Assert.False(string.IsNullOrEmpty(camera.Reason));
            Assert.Throws<IOException>(() => reports.Cameras.Select(lens.Id, true, "bench"));
        }
    }

    [Theory]
    [InlineData("""{"rtsp_url":"disable"}""", "已关闭")]
    [InlineData("""{"liveview":{"local":"disabled"}}""", "已关闭")]
    [InlineData("""{"rtsp_url":"rtsp://other.invalid/path"}""", "不支持")]
    [InlineData("""{"rtsp_url":"rtsps:invalid","liveview":{"local":"rtsps"}}""", "确认")]
    [InlineData("""{"rtsp_url":null,"liveview":{"local":"rtsps"}}""", "确认")]
    [InlineData("""{"ipcam_dev":"2"}""", "就绪")]
    [InlineData("""{"ipcam_dev":1}""", "就绪")]
    public void A_restricted_camera_is_discoverable_and_preserves_its_inventory(string delta, string reason)
    {
        var reports = Read(Ready);
        Change(reports, delta);
        Assert.Contains("cameras", reports.Observe([]).AvailableSections, StringComparer.Ordinal);
        var details = reports.Observe(["cameras"]);
        Assert.Equal("complete", Assert.Single(details.Sections).Coverage);
        var camera = Camera(details, "cameras/4");
        Assert.True(camera.Current);
        Assert.False(camera.Snapshot);
        Assert.False(camera.Live);
        Assert.Contains(reason, camera.Reason);
    }

    [Theory]
    [InlineData("""{"current_liveview":-1,"liveview":{"local":"rtsps"}}""", true)]
    [InlineData("""{"support_liveview_cams":[],"rtsp_url":"disable"}""", false)]
    [InlineData("""{"support_record_cams":[5],"rtsp_url":"rtsps://other.invalid"}""", true)]
    public void Unnumbered_stream_evidence_yields_only_a_default_source(string ipcam, bool allowed)
    {
        var reports = Read(ipcam);
        var observation = reports.Observe(["cameras"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        Assert.Equal(2, observation.Entities.Length);
        var camera = Camera(observation, "cameras/default");
        Assert.True(camera.Current);
        Assert.Equal(allowed, camera.Available);
        Assert.Equal(allowed, camera.Snapshot);
        Assert.Equal(allowed, camera.Live);
        if (allowed)
            Assert.Equal("cameras/default", reports.Cameras.Select(null, true, "bench"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"ipcam_dev":"0","support_liveview_cams":[]}""")]
    [InlineData("""{"support_record_cams":[4,5],"current_liveview":-1}""")]
    public void Inconclusive_reports_do_not_establish_hardware_presence_or_absence(string ipcam)
    {
        var reports = Read(ipcam);
        Assert.DoesNotContain("cameras", reports.Observe([]).AvailableSections, StringComparer.Ordinal);
        var observation = reports.Observe(["cameras"]);
        Assert.Equal("partial", Assert.Single(observation.Sections).Coverage);
        Assert.Equal("printer", Assert.Single(observation.Entities).Id);
    }

    [Fact]
    public void Camera_updates_do_not_create_unrelated_watch_changes()
    {
        var reports = new BambuReports();
        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE","bed_temper":32,"hms":[]}}""");
        string[] sections = ["status", "temperatures", "errors"];
        var before = reports.Observe(sections);
        Merge(reports, """{"print":{"msg":0,"ipcam":{"rtsp_url":"disable"}}}""");
        var after = reports.Observe(sections);
        Assert.Equal(before.Sections, after.Sections);
        Assert.Equal(before.Entities.SelectMany(e => e.Components), after.Entities.SelectMany(e => e.Components));
    }

    [Fact]
    public void Camera_deltas_alone_do_not_make_a_complete_inventory()
    {
        var reports = new BambuReports();
        Change(reports, Ready);
        var details = reports.Observe(["cameras"]);
        Assert.Equal("partial", Assert.Single(details.Sections).Coverage);
        Assert.True(Camera(details, "cameras/4").Live);
    }

    [Fact]
    public void Selection_is_exact_and_never_switches_the_current_lens()
    {
        var reports = Read(Ready);
        Assert.Equal("cameras/4", reports.Cameras.Select(null, true, "bench"));
        Assert.Equal("cameras/4", reports.Cameras.Select("cameras/4", false, "bench"));
        var unavailable = Assert.Throws<IOException>(() => reports.Cameras.Select("cameras/5", false, "bench"));
        Assert.Contains("选中", unavailable.Message);
        var missing = Assert.Throws<IOException>(() => reports.Cameras.Select("Cameras/4", true, "bench"));
        Assert.Contains("未找到", missing.Message);
        Assert.Contains("inspect --printerName bench --section cameras", missing.Message);
        Assert.Equal("cameras/4", reports.Cameras.Select(null, true, "bench"));
    }

    [Fact]
    public void Selection_rechecks_the_current_source_and_permissions_on_every_call()
    {
        var reports = Read(Ready);
        string id = reports.Cameras.Select(null, false, "bench");
        Merge(reports, """{"print":{"msg":1,"mc_percent":5}}""");
        Assert.Equal(id, reports.Cameras.Select(id, false, "bench"));
        Change(reports, """{"current_liveview":5}""");
        Assert.Throws<IOException>(() => reports.Cameras.Select(id, false, "bench"));
        Assert.Equal("cameras/5", reports.Cameras.Select(null, true, "bench"));
        Change(reports, """{"rtsp_url":"disable"}""");
        var disabled = Assert.Throws<IOException>(() => reports.Cameras.Select("cameras/5", true, "bench"));
        Assert.Contains("bench", disabled.Message);
        Assert.Contains("已关闭", disabled.Message);
        Change(reports, """{"rtsp_url":"rtsps://other.invalid/new"}""");
        Assert.Equal("cameras/5", reports.Cameras.Select(null, true, "bench"));

        Merge(reports, """{"print":{"msg":0,"gcode_state":"IDLE"}}""");
        var unknown = Assert.Throws<IOException>(() => reports.Cameras.Select("cameras/5", true, "bench"));
        Assert.Contains("无法确认", unknown.Message);
        Assert.DoesNotContain("未找到", unknown.Message);
        Assert.DoesNotContain("cameras", reports.Observe([]).AvailableSections, StringComparer.Ordinal);
    }

    [Fact]
    public void Incomplete_discovery_never_declares_an_unseen_lens_missing()
    {
        var reports = Read("""{"current_liveview":4,"liveview":{"local":"rtsps"}}""");
        Assert.Equal("cameras/4", reports.Cameras.Select(null, true, "bench"));
        var error = Assert.Throws<IOException>(() => reports.Cameras.Select("cameras/5", true, "bench"));
        Assert.Contains("无法确认", error.Message);
        Assert.DoesNotContain("未找到", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Selection_checks_only_the_requested_operation(bool live)
    {
        var camera = new PrinterCamera(null, null, true, true, !live, live, null);
        Assert.Equal("cameras/4", BambuCameraState.RequireOperation("cameras/4", camera, live, "bench"));
        var denied = Assert.Throws<IOException>(() => BambuCameraState.RequireOperation("cameras/4", camera, !live, "bench"));
        Assert.Contains(live ? "截图" : "实况", denied.Message);
    }

    [Theory]
    [InlineData("""{"ipcam":null}""")]
    [InlineData("""{"ipcam":{"current_liveview":-1}}""")]
    [InlineData("""{"ipcam":{"support_liveview_cams":[5]}}""")]
    [InlineData("""{"ipcam":{"current_liveview":false}}""")]
    [InlineData("""{"ipcam":{"rtsp_url":"private-secret"}}""")]
    public void Invalid_incremental_data_cannot_reuse_permissions_or_leak_raw_values(string update)
    {
        var reports = Read(Ready);
        Merge(reports, $$$"""{"print":{{{update}}}}""");
        var error = Assert.Throws<IOException>(() => reports.Cameras.Select("cameras/4", false, "bench"));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.DoesNotContain("other.invalid", error.ToString());
    }

    [Fact]
    public void Ambiguous_identity_prompts_for_an_explicit_id_without_guessing()
    {
        var reports = Read("""{"support_liveview_cams":[4,5],"liveview":{"local":"rtsps"}}""");
        var error = Assert.Throws<IOException>(() => reports.Cameras.Select(null, false, "bench"));
        Assert.Contains("--camera", error.Message);
    }

    [Fact]
    public void Missing_lens_errors_echo_only_well_formed_ids()
    {
        var reports = Read(Ready);
        var missing = Assert.Throws<IOException>(() => reports.Cameras.Select("cameras/8", true, "bench"));
        Assert.Contains("cameras/8", missing.Message);
        var invalid = Assert.Throws<IOException>(() => reports.Cameras.Select("rtsps://secret", true, "bench"));
        Assert.DoesNotContain("secret", invalid.Message);
    }

    private static BambuReports Read(string ipcam)
    {
        var reports = new BambuReports();
        Merge(reports, $$$$"""{"print":{"msg":0,"ipcam":{{{{ipcam}}}}}}""");
        return reports;
    }

    private static void Change(BambuReports reports, string ipcam) =>
        Merge(reports, $$$$"""{"print":{"msg":1,"ipcam":{{{{ipcam}}}}}}""");

    private static void Merge(BambuReports reports, string payload) =>
        Assert.True(reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload)), DateTimeOffset.UtcNow));

    private static PrinterCamera Camera(PrinterObservation observation, string id)
    {
        Assert.Contains(new PrinterRelation("printer", "contains", id), observation.Relations);
        var component = Assert.Single(Assert.Single(observation.Entities, entity => entity.Id == id).Components);
        Assert.Equal("faber.camera", component.Type);
        Assert.Equal(1, component.SchemaVersion);
        Assert.DoesNotContain("secret", component.PayloadJson);
        Assert.DoesNotContain("other.invalid", component.PayloadJson);
        return JsonSerializer.Deserialize(component.PayloadJson, ComponentJson.Default.PrinterCamera)!;
    }
}
