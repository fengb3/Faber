using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

public sealed class BambuFileChannelTests
{
    private const string Filename = "sample.gcode.3mf";
    private const string NewName = "sample_1.gcode.3mf";
    private const string Root = "/media/usb0/";
    private const string HelloMd5 = "5d41402abc4b2a76b9719d911017c592";

    [Theory]
    [InlineData(0xAE02013Fu, true)]
    [InlineData(0x0001013Fu, false)]
    [InlineData(0xAB02013Eu, false)]
    public async Task FileRepliesRecognizeTheX2DChannelWithVariableHighByte(uint channel, bool valid)
    {
        await using var wire = new MemoryStream();
        await FrameAsync(wire, new byte[4], CancellationToken.None, 0x01013f);
        await FrameAsync(wire, """{"mtype":12291,"sequence":0,"result":0,"reply":{}}"""u8.ToArray(),
            CancellationToken.None, unchecked((int)channel));
        await using var files = new BambuFileChannel(new ReplyStream(wire.ToArray()));
        var login = files.LoginAsync("FAKECODE", CancellationToken.None);
        if (valid) await login;
        else await Assert.ThrowsAsync<IOException>(() => login);
    }

    private sealed class ReplyStream(byte[] responses) : MemoryStream(responses, writable: false)
    {
        public List<byte> Requests { get; } = [];

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Requests.AddRange(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task InterruptedPathProbeStopsBeforeUpload()
    {
        // Replay a truncated response so EOF is deterministic even when TCP close is delayed.
        var directory = Directory.CreateTempSubdirectory("faber-wire-");
        try
        {
            string path = Path.Combine(directory.FullName, Filename);
            await File.WriteAllTextAsync(path, "hello");
            await using var wire = new MemoryStream();
            await ReplyAsync(wire, new() { ["cmdtype"] = 7, ["sequence"] = 1 }, 0,
                new() { ["storage"] = new JsonArray("udisk"), ["upload_storage"] = new JsonArray("udisk") }, CancellationToken.None);
            wire.Write([0x10, 0, 0, 0]);
            var stream = new ReplyStream(wire.ToArray());
            await using var files = new BambuFileChannel(stream);
            await Assert.ThrowsAsync<EndOfStreamException>(() =>
                BambuStorage.StoreOnChannelAsync(files, new("usb", path, Filename), CancellationToken.None));
            await using var sent = new MemoryStream(stream.Requests.ToArray());
            await RequestAsync(sent, 7, CancellationToken.None);
            var probe = await RequestAsync(sent, 4, CancellationToken.None);
            Assert.Equal(Root + Filename, (string?)probe["req"]?["path"]);
            Assert.Equal(sent.Length, sent.Position);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("identical")]
    [InlineData("different")]
    [InlineData("unknown")]
    [InlineData("badDigest")]
    public async Task VerifiedStorageUsesFullPathAndDoesNotOverwrite(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("faber-wire-");
        try
        {
            string path = Path.Combine(directory.FullName, Filename);
            await File.WriteAllTextAsync(path, "hello");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            using var peer = new TcpClient();
            var connect = peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
            using var server = await listener.AcceptTcpClientAsync(token);
            await connect;
            await using var files = new BambuFileChannel(peer.GetStream());
            var exercise = ExerciseAsync(files, path, scenario, token);
            await ServeAsync(server.GetStream(), scenario, token);
            server.Close();
            await exercise;
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task ExerciseAsync(BambuFileChannel files, string source, string scenario, CancellationToken token)
    {
        await files.LoginAsync("FAKECODE", token);
        var save = BambuStorage.StoreOnChannelAsync(files, new("usb", source, Filename), token);
        if (scenario is "identical" or "different")
        {
            var result = await save;
            Assert.Equal(Root + (scenario == "identical" ? Filename : NewName), result.Path);
            Assert.Equal(scenario == "identical", result.Reused);
        }
        else await Assert.ThrowsAnyAsync<IOException>(() => save);
    }

    private static async Task ServeAsync(Stream stream, string scenario, CancellationToken token)
    {
        var login = await ReadAsync(stream, token);
        Assert.Equal(16, login.Length);
        Assert.True(login.AsSpan(8).SequenceEqual("FAKECODE"u8));
        await FrameAsync(stream, new byte[4], token, 0x01013f);
        await ReadAsync(stream, token);
        await FrameAsync(stream, """{"mtype":12291,"sequence":0,"result":0,"reply":{}}"""u8.ToArray(), token);
        var ability = await RequestAsync(stream, 7, token);
        await ReplyAsync(stream, ability, 0, new() { ["storage"] = new JsonArray("udisk"), ["upload_storage"] = new JsonArray("udisk") }, token);
        var probe = await RequestAsync(stream, 4, token);
        Assert.Equal(Root + Filename, (string?)probe["req"]?["path"]);
        if (scenario == "unknown") { await ReplyAsync(stream, probe, 2, new(), token); return; }
        string digest = scenario == "badDigest" ? new string('0', 32) : HelloMd5;
        byte[] bytes = "hello"u8.ToArray();
        if (scenario == "different") { bytes = "world"u8.ToArray(); digest = "7d793037a0760186574b0282f2f435e7"; }
        await DownloadAsync(stream, probe, bytes, digest, token);
        if (scenario != "different") return;
        await VerifyNewPathAsync(stream, token);
    }

    private static async Task VerifyNewPathAsync(Stream stream, CancellationToken token)
    {
        var next = await RequestAsync(stream, 4, token);
        Assert.Equal(Root + NewName, (string?)next["req"]?["path"]);
        await ReplyAsync(stream, next, 15, new() { ["file"] = Root + NewName }, token);
        var init = await RequestAsync(stream, 5, token);
        Assert.Equal(NewName, (string?)init["req"]?["path"]);
        await ReplyAsync(stream, init, 1, new() { ["chunk_size"] = 255, ["offset"] = 0 }, token);
        var fragment = await ReadAsync(stream, token);
        Assert.True(fragment.AsSpan().EndsWith("\n\nhello"u8));
        var command = JsonNode.Parse(fragment.AsSpan(0, fragment.Length - 7))!;
        Assert.Equal(HelloMd5, (string?)command["req"]?["file_md5"]);
        Assert.Equal((int?)init["sequence"], (int?)command["sequence"]);
        await ReplyAsync(stream, init, 0, new(), token);
        var verify = await RequestAsync(stream, 4, token);
        Assert.Equal(Root + NewName, (string?)verify["req"]?["path"]);
        await DownloadAsync(stream, verify, "hello"u8.ToArray(), HelloMd5, token);
    }

    internal static Task DownloadAsync(Stream stream, JsonObject request, byte[] data, string digest, CancellationToken token) =>
        ReplyAsync(stream, request, 0, new() { ["total"] = data.Length, ["offset"] = 0, ["size"] = data.Length, ["file_md5"] = digest }, token, data);

    internal static async Task<JsonObject> RequestAsync(Stream stream, int expected, CancellationToken token)
    {
        var json = JsonNode.Parse(await ReadAsync(stream, token))!.AsObject();
        Assert.Equal(expected, (int?)json["cmdtype"]);
        return json;
    }

    internal static Task ReplyAsync(Stream stream, JsonObject request, int result, JsonObject reply, CancellationToken token, byte[]? data = null)
    {
        var response = new JsonObject { ["mtype"] = 12289, ["cmdtype"] = (int?)request["cmdtype"], ["sequence"] = (int?)request["sequence"],
            ["result"] = result, ["reply"] = reply };
        byte[] json = Encoding.UTF8.GetBytes(response.ToJsonString());
        return FrameAsync(stream, data is null ? json : [.. json, 10, 10, .. data], token);
    }

    internal static async Task FrameAsync(Stream stream, byte[] data, CancellationToken token, int channel = 0x02013f)
    {
        byte[] header = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), channel);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(data, token);
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[16];
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        Assert.InRange(length, 0, 1024 * 1024);
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }
}
