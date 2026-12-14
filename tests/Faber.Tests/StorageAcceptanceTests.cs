using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Faber.Drivers.Bambu;
using Faber.Sdk;
using static Faber.Tests.BambuFileChannelTests;

namespace Faber.Tests;

public sealed class StorageAcceptanceTests
{
    private const string Serial = "20P000000000000";
    private const string Filename = "part.gcode.3mf";
    private const string UsbRoot = "/media/usb0/";
    private const string Digest = "4754d8cf7015183f70ef8145b64ac031";

    private sealed class LocalPrinter : ICurrentPrinter
    {
        public PrinterTarget GetTarget(string expectedDriverKey) => new("sample", new("127.0.0.1", Serial));
        public string ReadCredential(string expectedDriverKey) => "FAKECODE";
    }

    [Fact]
    public void UnavailableUsbNeverFallsBackToWritableHistory()
    {
        using var data = JsonDocument.Parse("""
            {"storage":["emmc"],"upload_storage":["emmc","udisk"],"allow_internal_model_download":true}
            """);
        var storage = BambuStorage.Describe(data.RootElement);
        Assert.Throws<InvalidOperationException>(() => JobCommands.SelectTarget(storage, null, Filename, print: false));
        Assert.Throws<InvalidOperationException>(() => JobCommands.SelectTarget(storage, "usb", Filename, print: false));
        Assert.Equal("internal", JobCommands.SelectTarget(storage, "internal", Filename, print: false).Id);
        Assert.Throws<InvalidOperationException>(() => JobCommands.SelectTarget(storage, "internal", "part.gcode", print: false));
        Assert.Throws<InvalidOperationException>(() => JobCommands.SelectTarget(storage, "internal", Filename, print: true));
    }

    [Theory]
    [InlineData("verified", "stored")]
    [InlineData("differentReadback", "failed")]
    [InlineData("badOffset", "unknown")]
    [InlineData("refuseInit", "failed")]
    [InlineData("noSpace", "failed")]
    [InlineData("refuseFinal", "failed")]
    [InlineData("unknownResult", "unknown")]
    [InlineData("disconnected", "unknown")]
    [InlineData("wrongSequence", "unknown")]
    [InlineData("incomplete", "unknown")]
    [InlineData("race", "notSent")]
    [InlineData("cancelBeforeUpload", "notSent")]
    [InlineData("cancelAfterUpload", "unknown")]
    public async Task VerifiedTransferSkipsTwoOccupiedNamesAndNeverResends(string scenario, string expected)
    {
        var home = Directory.CreateTempSubdirectory("faber-upload-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var bytes = Encoding.ASCII.GetBytes(new string('A', 1024) + new string('B', 1024) + "C");
            string source = Path.Combine(home.FullName, Filename);
            await File.WriteAllBytesAsync(source, bytes, deadline.Token);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var root = BrokerPrinter.CreateRoot();
            using var leaf = BrokerPrinter.IssuePrinterCertificate(Serial, root);
            var storage = new BambuStorage(new LocalPrinter(), ((IPEndPoint)listener.LocalEndpoint).Port, [root]);
            var transfer = storage.StoreAsync(new("usb", source, Filename), cancel.Token);
            for (int i = 0; i < (scenario == "race" ? 2 : 1); i++)
            {
                using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
                using var tls = new SslStream(peer.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = leaf,
                    EnabledSslProtocols = SslProtocols.Tls12,
                }, deadline.Token);
                await ExchangeAsync(tls, bytes, i == 1 ? "recheck" : scenario, cancel, deadline.Token);
            }
            var result = await transfer.WaitAsync(deadline.Token);
            Assert.False(listener.Pending());
            Assert.Equal(expected, result.Outcome);
            Assert.False(result.Reused);
            if (expected == "stored") Assert.Equal(UsbRoot + "part_2.gcode.3mf", result.Path);
            if (scenario == "race") Assert.Contains("冲突", result.Message);
        }
        finally { home.Delete(recursive: true); }
    }

    private static async Task ExchangeAsync(SslStream tls, byte[] bytes, string scenario,
        CancellationTokenSource cancel, CancellationToken token)
    {
        const string chosen = "part_2.gcode.3mf";
        var free = await FindFreePathAsync(tls, token);
        Assert.Equal(UsbRoot + chosen, (string?)free["req"]?["path"]);
        if (scenario == "cancelBeforeUpload") { await cancel.CancelAsync(); return; }
        await ReplyAsync(tls, free, 15, new() { ["file"] = UsbRoot + chosen }, token);
        if (scenario == "recheck") return;
        var init = await RequestAsync(tls, 5, token);
        Assert.Equal(chosen, (string?)init["req"]?["path"]);
        Assert.Equal("udisk", (string?)init["req"]?["storage"]);
        Assert.Equal(bytes.Length, (int?)init["req"]?["total"]);
        if (scenario is "refuseInit" or "race" or "noSpace")
        {
            int refusal = scenario switch { "race" => 19, "noSpace" => 20, _ => 2 };
            await ReplyAsync(tls, init, refusal, new(), token);
            return;
        }
        await ReplyAsync(tls, init, 1, new() { ["chunk_size"] = 1, ["offset"] = 0 }, token);
        await ReadChunksAsync(tls, init, bytes, token);
        if (scenario == "cancelAfterUpload") { await cancel.CancelAsync(); return; }
        if (scenario == "disconnected") { await tls.ShutdownAsync(); return; }
        if (scenario == "wrongSequence") init["sequence"] = 12345;
        if (scenario is "wrongSequence" or "refuseFinal" or "incomplete" or "unknownResult")
        {
            int result = scenario switch { "incomplete" => 1, "unknownResult" => 999, _ => 2 };
            await ReplyAsync(tls, init, result, new(), token);
            return;
        }
        await ReplyAsync(tls, init, 0, new(), token);
        var verify = await RequestAsync(tls, 4, token);
        Assert.Equal(UsbRoot + chosen, (string?)verify["req"]?["path"]);
        if (scenario == "differentReadback")
            await DownloadAsync(tls, verify, "hello"u8.ToArray(), "5d41402abc4b2a76b9719d911017c592", token);
        else
            await ReadbackAsync(tls, verify, bytes, scenario == "badOffset", token);
    }

    private static async Task<JsonObject> FindFreePathAsync(Stream tls, CancellationToken token)
    {
        await ReadAsync(tls, token);
        await FrameAsync(tls, new byte[4], token, 0x01013f);
        await ReadAsync(tls, token);
        await FrameAsync(tls, """{"mtype":12291,"sequence":0,"result":0,"reply":{}}"""u8.ToArray(), token);
        var ability = await RequestAsync(tls, 7, token);
        await ReplyAsync(tls, ability, 0, new() { ["storage"] = new JsonArray("udisk"), ["upload_storage"] = new JsonArray("udisk") }, token);
        foreach (string existing in new[] { Filename, "part_1.gcode.3mf" })
        {
            var probe = await RequestAsync(tls, 4, token);
            Assert.Equal(UsbRoot + existing, (string?)probe["req"]?["path"]);
            await DownloadAsync(tls, probe, "hello"u8.ToArray(), "5d41402abc4b2a76b9719d911017c592", token);
        }
        return await RequestAsync(tls, 4, token);
    }

    private static async Task ReadChunksAsync(Stream tls, JsonObject init, byte[] bytes, CancellationToken token)
    {
        for (int part = 0; part < 3; part++)
        {
            var packet = await ReadAsync(tls, token);
            int split = packet.AsSpan().IndexOf("\n\n"u8);
            var header = JsonNode.Parse(packet.AsSpan(0, split))!;
            Assert.Equal(5, (int?)header["cmdtype"]);
            Assert.Equal((int?)init["sequence"], (int?)header["sequence"]);
            var fragment = header["req"]!;
            Assert.Equal(part, (int?)fragment["frag_id"]);
            Assert.Equal(part * 1024, (int?)fragment["offset"]);
            int size = part == 2 ? 1 : 1024;
            Assert.Equal(size, (int?)fragment["size"]);
            Assert.Equal(part == 2 ? Digest : null, (string?)fragment["file_md5"]);
            Assert.True(bytes.AsSpan(part * 1024, size).SequenceEqual(packet.AsSpan(split + 2)));
        }
    }

    private static async Task ReadbackAsync(Stream tls, JsonObject verify, byte[] bytes, bool badOffset, CancellationToken token)
    {
        const int split = 1500;
        await ReplyAsync(tls, verify, 1, new() { ["offset"] = 0, ["total"] = bytes.Length, ["size"] = split }, token, bytes[..split]);
        await ReplyAsync(tls, verify, 0, new()
        {
            ["offset"] = badOffset ? split - 1 : split,
            ["total"] = bytes.Length,
            ["size"] = bytes.Length - split,
            ["file_md5"] = Digest,
        }, token, bytes[split..]);
    }
}
