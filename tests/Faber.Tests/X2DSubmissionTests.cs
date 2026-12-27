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
using Faber.Registry;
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
        "ipcam":{"timelapse":"disable"},"home_flag":256,
        "device":{"nozzle":{"exist":2,"info":[{"id":1,"diameter":0.6,"type":"HH01"}]},
        "extruder":{"info":[{"id":1,"hnow":1,"info":8}]}},
        "ams":{"ams_exist_bits":"1","tray_exist_bits":"3","ams":[{"id":"0","tray":[
        {"id":"0","tray_type":"PETG","tray_color":"00000000"},{"id":"1","tray_type":"PETG","tray_color":"112233FF"}]}]}}}
        """;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false, 2)]
    [InlineData(true, true, false, 3)]
    public Task OneCliInvocationUploadsReadsBackAndStartsOnlyWhenRequested(bool package, bool print, bool twoPlates, int mismatchAt = 0) =>
        RunSubmissionAsync(package, print, twoPlates, mismatchAt, changeConnection: false);

    [Fact]
    public Task AcceptedStartAfterConnectionChangeKeepsReceiptWithoutRetrying() =>
        RunSubmissionAsync(package: true, print: true, twoPlates: false, mismatchAt: 0, changeConnection: true);

    private static async Task RunSubmissionAsync(bool package, bool print, bool twoPlates, int mismatchAt, bool changeConnection)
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
            var content = SliceBytes(package, twoPlates, print);
            await File.WriteAllBytesAsync(path, content, token);
            var transfer = ServeFilesAsync(files, leaf, content, name, (print, mismatchAt), token);
            var registry = ManagedDrivers.Registry(home.FullName);
            registry.Add("home", "bambu", "lan", "127.0.0.1", Serial, Code);
            Action? beforeReceipt = changeConnection ? () => registry.SetConnection("home", "lan", "127.0.0.2", Serial) : null;
            var commands = print ? ServeMqttAsync(mqtt, name, package, twoPlates, mismatchAt, beforeReceipt, token) : Task.CompletedTask;
            await using var app = BuildSubmissionApp(registry, files, mqtt);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var previous = Console.Out;
            var previousError = Console.Error;
            Console.SetOut(output);
            Console.SetError(error);
            try
            {
                string[] options = (print, twoPlates) switch
                {
                    (true, true) => ["--print", "--plate", "2", "--filament", "1=ams-0/slot-0", "--option", "bedLeveling=auto", "--option", "timelapse=false"],
                    (true, false) => ["--print", "--filament", "1=ams-0/slot-1"],
                    _ => [],
                };
                var cli = app.RunAsync(["job", "send", "--printerName", "home", "--file", path, .. options]);
                await Task.WhenAll(transfer, commands, cli).WaitAsync(token);
                Assert.Equal(mismatchAt == 0 && !changeConnection ? 0 : 1, await cli);
            }
            finally
            {
                Console.SetOut(previous);
                Console.SetError(previousError);
            }
            if (changeConnection)
            {
                VerifyChangedConnection(output.ToString(), error.ToString(), registry.Get("home"), mqtt);
                return;
            }
            VerifySubmission(output.ToString(), print, registry.Get("home").Association?.JobId, mismatchAt, files, mqtt);
        }
        finally { home.Delete(recursive: true); }
    }

    private static CliApplication BuildSubmissionApp(PrinterRegistry registry, TcpListener files, BrokerPrinter mqtt)
    {
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { "bambu/lan" }));
        builder.Services.AddKeyedScoped<IPrinterDriver>("bambu/lan", (sp, _) => new BambuLanDriver(sp.GetRequiredService<CurrentPrinter>()));
        builder.Services.AddScoped(sp => new BambuStorage(sp.GetRequiredService<CurrentPrinter>(), ((IPEndPoint)files.LocalEndpoint).Port, [mqtt.Root]));
        builder.Services.AddKeyedScoped<IPrinterStorageDriver>("bambu/lan", (sp, _) => sp.GetRequiredService<BambuStorage>());
        builder.Services.AddKeyedScoped<IPrinterJobDriver>("bambu/lan", (sp, _) => new BambuJobs(sp.GetRequiredService<BambuStorage>(),
            ct => BambuJobSession.OpenAsync(BambuLanDriver.Bind(sp.GetRequiredService<CurrentPrinter>(), ct), mqtt.Port, [mqtt.Root], ct)));
        return PrinterApplication.Build(builder);
    }

    private static void VerifyChangedConnection(string output, string error, RegisteredPrinter updated, BrokerPrinter mqtt)
    {
        Assert.Equal(5, mqtt.RequestCount);
        Assert.Equal("127.0.0.2", updated.Host);
        Assert.Null(updated.Association);
        using var receipt = JsonDocument.Parse(output);
        Assert.True(receipt.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("701", receipt.RootElement.GetProperty("deviceTaskId").GetString());
        Assert.StartsWith("job-", receipt.RootElement.GetProperty("jobId").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("重试", error);
        Assert.Contains("已受理", error);
        Assert.Contains("关联", error);
        Assert.Contains("核对原设备", error);
        Assert.Contains("勿重发", error);
        Assert.Equal("association", Assert.Single(receipt.RootElement.GetProperty("localErrors").EnumerateArray()).GetString());
    }

    private static void VerifySubmission(string output, bool print, string? trackedJob, int mismatchAt, TcpListener files, BrokerPrinter mqtt)
    {
        using var result = JsonDocument.Parse(output);
        if (mismatchAt != 0)
        {
            Assert.False(result.RootElement.GetProperty("success").GetBoolean());
            Assert.Null(trackedJob);
            Assert.False(files.Pending());
            Assert.Equal(mismatchAt, mqtt.RequestCount);
            return;
        }
        Assert.Equal(print ? 5 : 0, mqtt.RequestCount);
        if (!print) Assert.Equal(0, mqtt.ConnectCount);
        Assert.True(result.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(print ? "701" : null, result.RootElement.GetProperty("deviceTaskId").GetString());
        var jobId = result.RootElement.GetProperty("jobId").GetString();
        Assert.StartsWith("job-", jobId, StringComparison.Ordinal);
        Assert.Equal(print ? jobId : null, trackedJob);
    }

    private const string Active = """
        {"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","print_type":"local","task_id":"701",
        "subtask_name":"pair","gcode_file":"/data/Metadata/plate_2.gcode","plate_idx":2,"s_obj":[],"fun":"2000000000000"}}
        """;

    private sealed class LoopbackPrinter : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => new("home", new("127.0.0.1", Serial));
        public string ReadCredential(string expectedDriverKey) => Code;
    }

    [Fact]
    public async Task StorageExplainsInvalidHandshakeBeforeLogin()
    {
        using var files = new TcpListener(IPAddress.Loopback, 0);
        files.Start();
        using var root = BrokerPrinter.CreateRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var storage = new BambuStorage(new LoopbackPrinter(), ((IPEndPoint)files.LocalEndpoint).Port, [root]);
        var opening = storage.GetStorageAsync(deadline.Token);
        using var client = await files.AcceptTcpClientAsync(deadline.Token);
        await client.GetStream().WriteAsync("not a TLS reply"u8.ToArray(), deadline.Token);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => opening);
        Assert.Contains("文件服务", error.Message);
        Assert.DoesNotContain(Code, error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileChannelSendsTlsCloseNotifyEvenWhenLoginIsRejected(bool reject)
    {
        using var root = BrokerPrinter.CreateRoot();
        using var leaf = BrokerPrinter.IssuePrinterCertificate(Serial, root);
        using var files = new TcpListener(IPAddress.Loopback, 0);
        files.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var storage = new BambuStorage(new LoopbackPrinter(), ((IPEndPoint)files.LocalEndpoint).Port, [root]);
        var opening = storage.OpenAsync(token);
        using var peer = await files.AcceptTcpClientAsync(token);
        using var tls = new SslStream(peer.GetStream());
        if (reject)
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = leaf, EnabledSslProtocols = SslProtocols.Tls12 }, token);
            await BambuFileChannelTests.ReadAsync(tls, token);
            await BambuFileChannelTests.FrameAsync(tls, new byte[] { 1, 0, 0, 0 }, token, 0x01013f);
            await Assert.ThrowsAsync<IOException>(() => opening);
        }
        else
        {
            await FileLoginAsync(tls, leaf, token);
            await using var channel = await opening;
        }

        // SslStream reports zero for both TCP EOF and close_notify. Require an actual TLS 1.2 alert first.
        byte[] record = new byte[1];
        Assert.Equal(1, await peer.Client.ReceiveAsync(record, SocketFlags.Peek, token));
        Assert.Equal(21, record[0]);
        Assert.Equal(0, await tls.ReadAsync(record, token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileServiceCanUseOnlyAnIssuerFromTheVerifiedPrinter(bool samePrinter)
    {
        using var root = BrokerPrinter.CreateRoot();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=File issuer {Guid.NewGuid():N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.Create(root, now.AddHours(-2), now.AddHours(2), RandomNumberGenerator.GetBytes(16));
        using var issuer = certificate.CopyWithPrivateKey(key);
        using var leaf = BrokerPrinter.IssuePrinterCertificate(Serial, issuer);
        using var mqttLeaf = BrokerPrinter.IssuePrinterCertificate(samePrinter ? Serial : "other", issuer);
        using var mqtt = new TcpListener(IPAddress.Loopback, 0);
        using var files = new TcpListener(IPAddress.Loopback, 0);
        mqtt.Start();
        files.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var storage = new BambuStorage(new LoopbackPrinter(), ((IPEndPoint)files.LocalEndpoint).Port,
            [root], ((IPEndPoint)mqtt.LocalEndpoint).Port);
        var mqttHandshake = HandshakeAsync(mqtt, mqttLeaf, [certificate, root], token);
        var first = HandshakeAsync(files, leaf, null, token);
        var opening = storage.OpenAsync(token);
        // Finish the initial handshake before accepting the retry on the same listener.
        await first;
        if (!samePrinter)
        {
            await Assert.ThrowsAnyAsync<IOException>(() => opening);
            Assert.False(files.Pending());
        }
        else
        {
            var accept = files.AcceptTcpClientAsync(token).AsTask();
            if (await Task.WhenAny(accept, opening) == opening) await opening;
            using var peer = await accept;
            using var tls = new SslStream(peer.GetStream());
            await FileLoginAsync(tls, leaf, token);
            await using var channel = await opening;
        }
        await mqttHandshake;
    }

    private static async Task HandshakeAsync(TcpListener listener, X509Certificate2 leaf, X509Certificate2Collection? chain, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(peer.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = SslStreamCertificateContext.Create(leaf, chain, offline: true),
                EnabledSslProtocols = SslProtocols.Tls12,
            }, token);
            if (chain is null) Assert.Equal(0, await tls.ReadAsync(new byte[1], token));
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException)
        {
            // A rejected handshake may close the socket or return a TLS alert.
        }
    }

    [Fact]
    public async Task ReadOnlyObjectLookupRejectsIncompleteRefreshThenRecoversWithoutControl()
    {
        await using var mqtt = await BrokerPrinter.StartAsync(Serial, Code);
        using var leaf = BrokerPrinter.IssuePrinterCertificate(Serial, mqtt.Root);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var storage = new BambuStorage(new LoopbackPrinter(), ((IPEndPoint)listener.LocalEndpoint).Port, [mqtt.Root]);
        var driver = new BambuJobs(storage, ct => BambuJobSession.OpenAsync(("127.0.0.1", Serial, Code), mqtt.Port, [mqtt.Root], ct));

        async Task<CurrentPlate> ReadAsync(string refreshed)
        {
            var files = ProjectFilesAsync(listener, leaf, "objects", token);
            var lookup = driver.GetObjectsAsync(token);
            foreach (string frame in new[] { Active, refreshed })
            {
                var request = await mqtt.JobRequests.Reader.ReadAsync(token);
                using var json = JsonDocument.Parse(request.Payload);
                Assert.Equal("pushall", json.RootElement.GetProperty("pushing").GetProperty("command").GetString());
                await mqtt.ReportAsync(frame, token);
            }
            await files;
            return await lookup;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(Active.Replace("\"s_obj\":[]", "\"s_obj\":null", StringComparison.Ordinal)));
        Assert.Equal(2, mqtt.RequestCount);
        var plate = await ReadAsync(Active.Replace("[]", "[480]", StringComparison.Ordinal));
        Assert.Equal(480, Assert.Single(plate.Objects, item => item.Skipped).Id);
        Assert.Equal(444, Assert.Single(plate.Objects, item => !item.Skipped).Id);
        Assert.NotNull(plate.Image);
        Assert.Equal(4, mqtt.RequestCount);
    }

    [Theory]
    [InlineData("objects")]
    [InlineData("no-image")]
    [InlineData("skip")]
    [InlineData("skip-plate-changed")]
    [InlineData("skip-path-changed")]
    [InlineData("skip-plate-restored")]
    [InlineData("switch")]
    [InlineData("switch-plate")]
    public async Task ExternalProjectIsReadFromPrinterAndRecheckedBeforeAndAfterSkip(string scenario)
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
        else if (scenario is "switch" or "switch-plate")
            await Assert.ThrowsAsync<InvalidOperationException>(() => driver.SkipAsync(444, token));
        else
        {
            var result = await driver.SkipAsync(444, token);
            Assert.Equal("accepted", result.Outcome);
            var readback = Assert.IsType<JobReadback>(result.Readback);
            Assert.Equal("701", readback.DeviceTaskId);
            Assert.Equal([444], Assert.IsType<int[]>(readback.Skipped));
            if (scenario == "skip") Assert.True(readback.Matches);
            else Assert.Null(readback.Matches);
        }
        await Task.WhenAll(control, exchange);
        Assert.Equal(scenario.StartsWith("skip", StringComparison.Ordinal) ? 4 : 2, mqtt.RequestCount);
    }

    private static async Task ProjectReportsAsync(BrokerPrinter broker, string scenario, CancellationToken token)
    {
        await broker.Request.Task.WaitAsync(token);
        await broker.ReportAsync(Active, token);
        await broker.SecondRequest.Task.WaitAsync(token);
        string otherPlate = Active.Replace("plate_2.gcode", "plate_1.gcode", StringComparison.Ordinal)
            .Replace("\"plate_idx\":2", "\"plate_idx\":1", StringComparison.Ordinal);
        string refreshed = scenario switch
        {
            "switch" => Active.Replace("701", "702", StringComparison.Ordinal),
            "switch-plate" => otherPlate,
            _ => Active,
        };
        await broker.ReportAsync(refreshed, token);
        if (!scenario.StartsWith("skip", StringComparison.Ordinal)) return;
        var skipped = await broker.ThirdRequest.Task.WaitAsync(token);
        using var json = JsonDocument.Parse(skipped.Payload);
        var body = json.RootElement.GetProperty("print");
        Assert.Equal("skip_objects", body.GetProperty("command").GetString());
        Assert.Equal(444, Assert.Single(body.GetProperty("obj_list").EnumerateArray()).GetInt32());
        string? sequence = body.GetProperty("sequence_id").GetString();
        await broker.ReportAsync($$$"""{"print":{"command":"skip_objects","sequence_id":"{{{sequence}}}","result":"SUCCESS"}}""", token);
        // The fourth request is a readback pushall, distinct from the skip receipt.
        for (int i = 0; i < 4; i++) await broker.JobRequests.Reader.ReadAsync(token);
        if (scenario == "skip-plate-restored")
            await broker.ReportAsync("""{"print":{"msg":1,"plate_idx":1,"gcode_file":"/data/Metadata/plate_1.gcode"}}""", token);
        string readback = scenario switch
        {
            "skip-plate-changed" => otherPlate,
            "skip-path-changed" => Active.Replace("/data/Metadata/", "Metadata/", StringComparison.Ordinal),
            _ => Active,
        };
        await broker.ReportAsync(readback.Replace("[]", "[444]", StringComparison.Ordinal), token);
    }

    private static async Task ProjectFilesAsync(TcpListener listener, X509Certificate2 leaf, string scenario, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = new SslStream(peer.GetStream());
        await FileLoginAsync(stream, leaf, token);
        const string xml = """
            <config><plate><metadata key="index" value="1"/><metadata key="label_object_enabled" value="false"/>
            <object identify_id="1" name="single"/></plate>
            <plate><metadata key="index" value="2"/><metadata key="label_object_enabled" value="true"/>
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

    private static byte[] SliceBytes(bool package, bool twoPlates, bool print)
    {
        const string instructions = """
            ; HEADER_BLOCK_START
            ; filament: 1
            ; HEADER_BLOCK_END
            ; CONFIG_BLOCK_START
            ; printer_model = Bambu Lab X2D
            ; filament_type = PETG
            ; filament_colour = #112233
            ; physical_extruder_map = 1,0
            ; nozzle_diameter = 0.6,0.6
            ; nozzle_volume_type = High Flow,High Flow
            ; filament_map = 1
            ; filament_nozzle_map = 0
            ; CONFIG_BLOCK_END
            G1 X10 Y10 E1
            """;
        if (!package) return Encoding.UTF8.GetBytes(instructions);
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "Metadata/plate_1.gcode", instructions);
            const string settings = """
                group_id="0" nozzle_diameter="0.60" volume_type="High Flow"/>
                <nozzle id="0" extruder_id="1" nozzle_diameter="0.6" volume_type="High Flow"/></plate>
                """;
            const string first = """<plate><metadata key="index" value="1"/><metadata key="printer_model_id" value="N6"/><filament id="1" type="PETG" color="#112233" """ + settings;
            const string second = """<plate><metadata key="index" value="2"/><metadata key="printer_model_id" value=""/><filament id="1" type="PETG" color="#00000000" """ + settings;
            if (twoPlates)
            {
                Add(zip, "Metadata/project_settings.config", """{"printer_model":"Bambu Lab X2D"}""");
                Add(zip, "Metadata/plate_2.gcode", instructions.Replace("#112233", "#00000000", StringComparison.Ordinal));
            }
            // A conflicting plate must still be storable without --print and
            // must not interfere with printing a different plate.
            string plateOne = !print || twoPlates
                ? first.Replace("</plate>", """<metadata key="filament_maps" value="2"/></plate>""", StringComparison.Ordinal)
                : first;
            Add(zip, "Metadata/slice_info.config", $"<config>{plateOne}{(twoPlates ? second : string.Empty)}</config>");
        }
        return bytes.ToArray();
    }

    private static void Add(ZipArchive zip, string path, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open());
        writer.Write(content);
    }

    private static async Task ServeMqttAsync(BrokerPrinter broker, string name, bool package, bool twoPlates, int mismatchAt,
        Action? beforeReceipt, CancellationToken token)
    {
        string? title = null;
        int expected = mismatchAt == 0 ? 5 : mismatchAt;
        for (int index = 0; index < expected; index++)
        {
            var message = await broker.JobRequests.Reader.ReadAsync(token);
            using var doc = JsonDocument.Parse(message.Payload);
            if (doc.RootElement.TryGetProperty("pushing", out _))
            {
                string status = StatusForRequest(title, twoPlates, index + 1 == mismatchAt);
                await broker.ReportAsync(status, token);
                continue;
            }
            Assert.Null(title);
            var command = doc.RootElement.GetProperty("print");
            string action = package ? "project_file" : "gcode_file";
            Assert.Equal(action, command.GetProperty("command").GetString());
            Assert.Equal(twoPlates ? 0 : 1, Assert.Single(command.GetProperty("ams_mapping").EnumerateArray()).GetInt32());
            if (package) VerifyProjectCommand(command, name, twoPlates);
            else Assert.Equal("/media/usb0/" + name, command.GetProperty("param").GetString());
            title = package ? command.GetProperty("subtask_name").GetString() : name;
            string? seq = command.GetProperty("sequence_id").GetString();
            beforeReceipt?.Invoke();
            await broker.ReportAsync($$$"""{"print":{"command":"{{{action}}}","sequence_id":"{{{seq}}}","result":"SUCCESS","err_code":0}}""", token);
        }
        Assert.Equal(mismatchAt == 0, title is not null);
    }

    private static string StatusForRequest(string? title, bool twoPlates, bool mismatch) => title switch
    {
        null when mismatch => Report.Replace("HH01", "HS01", StringComparison.Ordinal),
        null => Report,
        _ when twoPlates => Active.Replace("pair", title, StringComparison.Ordinal),
        _ => Report.Replace("FAILED", "RUNNING", StringComparison.Ordinal)
            .Replace("700", "701", StringComparison.Ordinal).Replace("previous", title, StringComparison.Ordinal),
    };

    private static void VerifyProjectCommand(JsonElement command, string name, bool twoPlates)
    {
        Assert.Equal(name, command.GetProperty("file").GetString());
        Assert.Equal("file:///media/usb0/" + name, command.GetProperty("url").GetString());
        Assert.Equal(twoPlates ? "Metadata/plate_2.gcode" : "Metadata/plate_1.gcode", command.GetProperty("param").GetString());
        Assert.True(command.GetProperty("use_ams").GetBoolean());
        var mapping = Assert.Single(command.GetProperty("ams_mapping2").EnumerateArray());
        Assert.Equal(0, mapping.GetProperty("ams_id").GetInt32());
        Assert.Equal(twoPlates ? 0 : 1, mapping.GetProperty("slot_id").GetInt32());
        if (!twoPlates) return;
        Assert.False(command.GetProperty("bed_leveling").GetBoolean());
        Assert.Equal(2, command.GetProperty("auto_bed_leveling").GetInt32());
        Assert.False(command.GetProperty("timelapse").GetBoolean());
    }

    private static async Task ServeFilesAsync(TcpListener listener, X509Certificate2 leaf, byte[] bytes, string name,
        (bool Print, int MismatchAt) scenario, CancellationToken token)
    {
        int connections = scenario switch
        {
            (false, _) => 2,
            (true, 2) => 1,
            _ => 3,
        };
        for (int connection = 0; connection < connections; connection++)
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
