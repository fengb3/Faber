using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Faber.Drivers.Bambu;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Printer scope output")]
public sealed class X2DSubmissionTests
{
    private const string Serial = "20P000000000000";
    private const string Code = "FAKECODE";
    private const string Report = """
        {"print":{"command":"push_status","msg":0,"gcode_state":"FAILED","task_id":"700","subtask_name":"previous",
        "ams":{"ams_exist_bits":"1","tray_exist_bits":"2","ams":[{"id":"0","tray":[{"id":"1","tray_type":"PETG","tray_color":"112233FF"}]}]}}}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneCliInvocationUploadsReadsBackAndStartsOnce(bool package)
    {
        var home = Directory.CreateTempSubdirectory("faber-job-loopback-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            await using var mqtt = await BrokerPrinter.StartAsync(Serial, Code);
            using var leaf = BrokerPrinter.IssuePrinterCertificate(Serial, mqtt.Root);
            using var files = new TcpListener(IPAddress.Loopback, 0);
            files.Start();
            string name = package ? "pair.gcode.3mf" : "pair.gcode";
            string path = Path.Combine(home.FullName, name);
            var content = SliceBytes(package);
            await File.WriteAllBytesAsync(path, content, token);
            var transfer = ServeFilesAsync(files, leaf, content, name, token);
            var commands = ServeMqttAsync(mqtt, name, package, token);
            var registry = ManagedDrivers.Registry(home.FullName);
            registry.Add("home", "bambu", "lan", "127.0.0.1", Serial, Code);
            var builder = CliApplication.CreateBuilder();
            builder.Services.AddSingleton(registry);
            builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { "bambu/lan" }));
            builder.Services.AddKeyedScoped<IPrinterDriver>("bambu/lan", (sp, _) => new BambuLanDriver(sp.GetRequiredService<CurrentPrinter>()));
            builder.Services.AddScoped(sp => new BambuStorage(sp.GetRequiredService<CurrentPrinter>(), ((IPEndPoint)files.LocalEndpoint).Port, [mqtt.Root]));
            builder.Services.AddKeyedScoped<IPrinterStorageDriver>("bambu/lan", (sp, _) => sp.GetRequiredService<BambuStorage>());
            builder.Services.AddKeyedScoped<IPrinterJobDriver>("bambu/lan", (sp, _) => new BambuJobs(sp.GetRequiredService<BambuStorage>(),
                ct => BambuJobSession.OpenAsync(BambuLanDriver.Bind(sp.GetRequiredService<CurrentPrinter>(), ct), mqtt.Port, [mqtt.Root], ct)));
            await using var app = PrinterApplication.Build(builder);
            using var output = new StringWriter();
            var previous = Console.Out;
            Console.SetOut(output);
            try
            {
                var cli = app.RunAsync(["job", "send", "--printerName", "home", "--file", path, "--print", "--filament", "1=ams-0/slot-1"]);
                await Task.WhenAll(transfer, commands, cli).WaitAsync(token);
                Assert.Equal(0, await cli);
            }
            finally { Console.SetOut(previous); }
            using var result = JsonDocument.Parse(output.ToString());
            Assert.True(result.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("701", result.RootElement.GetProperty("deviceTaskId").GetString());
            Assert.Equal(result.RootElement.GetProperty("jobId").GetString(), registry.Get("home").Association?.JobId);
            Assert.Equal(5, mqtt.RequestCount);
        }
        finally { home.Delete(recursive: true); }
    }

    private const string Active = """
        {"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","print_type":"local","task_id":"701",
        "subtask_name":"pair","gcode_file":"Metadata/plate_2.gcode","plate_idx":2,"s_obj":[],"fun":"2000000000000"}}
        """;

    private sealed class LoopbackPrinter : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => new("home", new("127.0.0.1", Serial));
        public string ReadCredential(string expectedDriverKey) => Code;
    }

    [Theory]
    [InlineData("objects")]
    [InlineData("no-image")]
    [InlineData("skip")]
    [InlineData("switch")]
    public async Task ExternalProjectIsReadFromPrinterAndRecheckedBeforeSkip(string scenario)
    {
        await using var mqtt = await BrokerPrinter.StartAsync(Serial, Code);
        using var leaf = BrokerPrinter.IssuePrinterCertificate(Serial, mqtt.Root);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var storage = new BambuStorage(new LoopbackPrinter(), ((IPEndPoint)listener.LocalEndpoint).Port, [mqtt.Root]);
        var driver = new BambuJobs(storage, ct => BambuJobSession.OpenAsync(("127.0.0.1", Serial, Code), mqtt.Port, [mqtt.Root], ct));
        var exchange = ProjectFilesAsync(listener, leaf, scenario, token);
        var control = ProjectReportsAsync(mqtt, scenario, token);
        if (scenario is "objects" or "no-image")
        {
            var plate = await driver.GetObjectsAsync(token);
            Assert.Equal([444, 480], plate.Objects.Select(o => o.Id));
            Assert.Equal(scenario == "objects", plate.Image is not null);
            Assert.Equal(2, plate.Plate);
        }
        else if (scenario == "switch")
            await Assert.ThrowsAsync<InvalidOperationException>(() => driver.SkipAsync(444, token));
        else
        {
            var result = await driver.SkipAsync(444, token);
            Assert.Equal("accepted", result.Outcome);
            Assert.True(result.Readback?.Matches);
            Assert.Equal([444], Assert.IsType<int[]>(result.Readback!.Skipped));
        }
        await Task.WhenAll(control, exchange);
        Assert.Equal(scenario == "skip" ? 4 : 2, mqtt.RequestCount);
    }

    private static async Task ProjectReportsAsync(BrokerPrinter broker, string scenario, CancellationToken token)
    {
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Active, token);
        await broker.SecondRequest.Task.WaitAsync(token);
        await broker.ReportAsync(scenario == "switch" ? Active.Replace("701", "702", StringComparison.Ordinal) : Active, token);
        if (scenario != "skip") return;
        var skipped = await broker.ThirdRequest.Task.WaitAsync(token);
        using var json = JsonDocument.Parse(skipped.Payload);
        var body = json.RootElement.GetProperty("print");
        Assert.Equal("skip_objects", body.GetProperty("command").GetString());
        Assert.Equal(444, Assert.Single(body.GetProperty("obj_list").EnumerateArray()).GetInt32());
        string? sequence = body.GetProperty("sequence_id").GetString();
        await broker.ReportAsync($$$"""{"print":{"command":"skip_objects","sequence_id":"{{{sequence}}}","result":"SUCCESS"}}""", token);
        // The fourth request is a readback pushall, distinct from the skip receipt.
        for (int i = 0; i < 4; i++) await broker.JobRequests.Reader.ReadAsync(token);
        await broker.ReportAsync(Active.Replace("[]", "[444]", StringComparison.Ordinal), token);
    }

    private static async Task ProjectFilesAsync(TcpListener listener, X509Certificate2 leaf, string scenario, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = new SslStream(peer.GetStream());
        await FileLoginAsync(stream, leaf, token);
        const string xml = """
            <config><plate><metadata key="index" value="2"/><metadata key="label_object_enabled" value="true"/>
            <object identify_id="444" name="left"/><object identify_id="480" name="right"/></plate></config>
            """;
        await ProjectMemberAsync(stream, "Metadata/slice_info.config", Encoding.UTF8.GetBytes(xml), token);
        if (scenario is "objects" or "no-image")
        {
            byte[]? png = scenario == "no-image" ? null : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAE0lEQVR4nGPYw8gABA/AJAOEAwAd8wJcwqewJgAAAABJRU5ErkJggg==");
            await ProjectMemberAsync(stream, "Metadata/pick_2.png", png, token);
        }
    }

    private static async Task ProjectMemberAsync(Stream stream, string name, byte[]? data, CancellationToken token)
    {
        var packet = await BambuFileChannelTests.ReadAsync(stream, token);
        int split = packet.AsSpan().IndexOf("\n\n"u8);
        var request = JsonNode.Parse(packet.AsSpan(0, split))!.AsObject();
        Assert.Equal("mem:/16", (string?)request["req"]?["path"]);
        using var blob = JsonDocument.Parse(packet.AsMemory(split + 2));
        Assert.Equal(name, blob.RootElement.GetProperty("file_rel_path").GetString());
        byte[] ack = data is null ? """{"result":1}"""u8.ToArray() : """{"result":0}"""u8.ToArray();
        await BambuFileChannelTests.ReplyAsync(stream, request, 1, new() { ["mem_dl_param_size"] = ack.Length }, token, ack);
        if (data is null) return;
        await BambuFileChannelTests.DownloadAsync(stream, request, data, FirmwareDigest(data), token);
    }

    private static byte[] SliceBytes(bool package)
    {
        const string instructions = """
            ; HEADER_BLOCK_START
            ; filament: 1
            ; HEADER_BLOCK_END
            ; CONFIG_BLOCK_START
            ; printer_model = Bambu Lab X2D
            ; filament_type = PETG
            ; filament_colour = #112233
            ; CONFIG_BLOCK_END
            G1 X10 Y10 E1
            """;
        if (!package) return Encoding.UTF8.GetBytes(instructions);
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var gcode = new StreamWriter(zip.CreateEntry("Metadata/plate_1.gcode").Open())) gcode.Write(instructions);
            using var xml = new StreamWriter(zip.CreateEntry("Metadata/slice_info.config").Open());
            xml.Write("""<config><plate><metadata key="index" value="1"/><metadata key="printer_model_id" value="N6"/><filament id="1" type="PETG" color="#112233"/></plate></config>""");
        }
        return bytes.ToArray();
    }

    private static async Task ServeMqttAsync(BrokerPrinter broker, string name, bool package, CancellationToken token)
    {
        string? title = null;
        for (int index = 0; index < 5; index++)
        {
            var message = await broker.JobRequests.Reader.ReadAsync(token);
            using var doc = JsonDocument.Parse(message.Payload);
            if (doc.RootElement.TryGetProperty("pushing", out _))
            {
                string status = title is null ? Report : Report.Replace("FAILED", "RUNNING", StringComparison.Ordinal)
                    .Replace("previous", title, StringComparison.Ordinal).Replace("700", "701", StringComparison.Ordinal);
                await broker.ReportAsync(status, token);
                continue;
            }
            Assert.Null(title);
            var command = doc.RootElement.GetProperty("print");
            string action = package ? "project_file" : "gcode_file";
            Assert.Equal(action, command.GetProperty("command").GetString());
            Assert.Equal(1, command.GetProperty("ams_mapping")[0].GetInt32());
            if (package) Assert.Equal("file:///media/usb0/" + name, command.GetProperty("url").GetString());
            else Assert.Equal("/media/usb0/" + name, command.GetProperty("param").GetString());
            title = package ? command.GetProperty("subtask_name").GetString() : name;
            string? seq = command.GetProperty("sequence_id").GetString();
            await broker.ReportAsync($$$"""{"print":{"command":"{{{action}}}","sequence_id":"{{{seq}}}","result":"SUCCESS","err_code":0}}""", token);
        }
        Assert.NotNull(title);
    }

    private static async Task ServeFilesAsync(TcpListener listener, X509Certificate2 leaf, byte[] bytes, string name, CancellationToken token)
    {
        for (int connection = 0; connection < 3; connection++)
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var tls = new SslStream(peer.GetStream());
            await FileLoginAsync(tls, leaf, token);
            if (connection != 2)
            {
                var ability = await BambuFileChannelTests.RequestAsync(tls, 7, token);
                await BambuFileChannelTests.ReplyAsync(tls, ability, 0, new() { ["storage"] = new JsonArray("udisk"), ["upload_storage"] = new JsonArray("udisk") }, token);
            }
            if (connection == 1) await ReceiveFileAsync(tls, bytes, name, token);
            if (connection != 0)
            {
                var verify = await BambuFileChannelTests.RequestAsync(tls, 4, token);
                Assert.Equal("/media/usb0/" + name, (string?)verify["req"]?["path"]);
                string hash = FirmwareDigest(bytes);
                await BambuFileChannelTests.DownloadAsync(tls, verify, bytes, hash, token);
            }
        }
    }

#pragma warning disable CA5351, S4790 // The file service's terminal reply contains a mandatory whole-file MD5.
    private static string FirmwareDigest(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));
#pragma warning restore CA5351, S4790

    private static async Task FileLoginAsync(SslStream tls, X509Certificate2 leaf, CancellationToken token)
    {
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = leaf, EnabledSslProtocols = SslProtocols.Tls12 }, token);
        var login = await BambuFileChannelTests.ReadAsync(tls, token);
        Assert.Equal(Code, Encoding.ASCII.GetString(login, 8, 8));
        await BambuFileChannelTests.FrameAsync(tls, new byte[4], token, 0x01013f);
        await BambuFileChannelTests.ReadAsync(tls, token);
        await BambuFileChannelTests.FrameAsync(tls, """{"mtype":12291,"sequence":0,"result":0,"reply":{}}"""u8.ToArray(), token);
    }

    private static async Task ReceiveFileAsync(Stream tls, byte[] bytes, string name, CancellationToken token)
    {
        var probe = await BambuFileChannelTests.RequestAsync(tls, 4, token);
        await BambuFileChannelTests.ReplyAsync(tls, probe, 15, new() { ["file"] = "/media/usb0/" + name }, token);
        var init = await BambuFileChannelTests.RequestAsync(tls, 5, token);
        Assert.Equal(name, (string?)init["req"]?["path"]);
        await BambuFileChannelTests.ReplyAsync(tls, init, 1, new() { ["chunk_size"] = 255, ["offset"] = 0 }, token);
        var fragment = await BambuFileChannelTests.ReadAsync(tls, token);
        int split = fragment.AsSpan().IndexOf("\n\n"u8);
        Assert.True(split > 0 && fragment.AsSpan(split + 2).SequenceEqual(bytes));
        await BambuFileChannelTests.ReplyAsync(tls, init, 0, new(), token);
    }
}
