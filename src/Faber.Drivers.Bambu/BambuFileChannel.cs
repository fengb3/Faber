using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Faber.Drivers.Bambu;

// One TLS channel, one RPC in flight. Lengths and sequence numbers belong to the device protocol.
internal sealed class StoragePathOccupiedException(string path) : IOException("存储路径已被占用。")
{
    internal string Name { get; } = path;
}

internal sealed class UploadRejectedException(int result) : IOException($"文件服务拒绝上传（错误码 {result}）。");

internal sealed class BambuFileChannel(Stream stream) : IAsyncDisposable
{
    private const int Control = 0x02013f;
    private int frameId;
    private int sequence;

    internal static async Task<BambuFileChannel> OpenAsync((string Host, string DeviceId, string AccessCode) target,
        int port, int mqttPort, X509Certificate2Collection roots, CancellationToken token)
    {
        SslStream tls;
        try
        {
            tls = await ConnectAsync(target.Host, port, target.DeviceId, roots, mqttPort, token);
        }
        catch (AuthenticationException ex)
        {
            throw new IOException("打印机文件服务 TLS 验证失败，请检查证书链与设备序列号。", ex);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new IOException("无法与打印机文件服务建立安全连接，请检查局域网和设备连接状态。", ex);
        }
        var channel = new BambuFileChannel(tls);
        try
        {
            await channel.LoginAsync(target.AccessCode, token);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    private static async Task<SslStream> ConnectAsync(string host, int port, string deviceId,
        X509Certificate2Collection roots, int mqttPort, CancellationToken token)
    {
        bool partial = false;
        var options = TlsOptions(deviceId, roots, () => partial = true);
        try
        {
            return await HandshakeAsync(host, port, options, token);
        }
        catch (AuthenticationException) when (partial)
        {
            // Some X2D file endpoints send only the leaf. Borrow issuer candidates from
            // the same printer's verified MQTT TLS handshake before sending any credentials.
            var issuers = new X509Certificate2Collection();
            try
            {
                var mqtt = await HandshakeAsync(host, mqttPort, TlsOptions(deviceId, roots, collect: issuers), token);
                await CloseAsync(mqtt);
                if (issuers.Count == 0) throw;
                options.CertificateChainPolicy!.ExtraStore.AddRange(issuers);
                return await HandshakeAsync(host, port, options, token);
            }
            finally
            {
                foreach (var issuer in issuers) issuer.Dispose();
            }
        }
    }

    private static async Task<SslStream> HandshakeAsync(string host, int port, SslClientAuthenticationOptions options, CancellationToken token)
    {
        var client = new TcpClient();
        SslStream? tls = null;
        try
        {
            await client.ConnectAsync(host, port, token);
            tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsClientAsync(options, token);
            return tls;
        }
        catch
        {
            if (tls is not null) await tls.DisposeAsync();
            client.Dispose();
            throw;
        }
    }

    private static SslClientAuthenticationOptions TlsOptions(string deviceId, X509Certificate2Collection roots,
        Action? incomplete = null, X509Certificate2Collection? collect = null)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.CustomTrustStore.AddRange(roots);
        return new()
        {
            TargetHost = deviceId,
            CertificateChainPolicy = policy,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
                BambuLanReader.ValidatePrinterCertificate(deviceId, cert, chain, errors, collect, incomplete),
        };
    }

    internal async Task LoginAsync(string code, CancellationToken token)
    {
        if (code.Length != 8 || !code.All(char.IsAscii)) throw new IOException("文件通道需要 8 位 LAN 访问码。");
        byte[] login = new byte[16];
        "bblp"u8.CopyTo(login);
        Encoding.ASCII.GetBytes(code, login.AsSpan(8));
        try { await WriteFrameAsync(0x01013f, login, default, token); }
        finally { CryptographicOperations.ZeroMemory(login); }
        var ack = await ReadFrameAsync(0x01013f, token);
        if (!ack.AsSpan().SequenceEqual(new byte[4])) throw new IOException("文件通道拒绝登录。");
        await WriteFrameAsync(Control, """{"sequence":0,"mtype":12291,"req":{"t_av":1,"mtype":12289,"peer_t":3,"pid":"faber","ver":"0.2.0"}}"""u8.ToArray(), default, token);
        using var setup = JsonDocument.Parse(await ReadFrameAsync(Control, token));
        var root = setup.RootElement;
        if (Int(root, "result") != 0 || Int(root, "mtype") != 12291 || Int(root, "sequence") != 0)
            throw new IOException("文件通道初始化失败。");
    }

    private async Task WriteFrameAsync(int channel, ReadOnlyMemory<byte> json, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        byte[] head = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(head, checked(json.Length + (data.IsEmpty ? 0 : data.Length + 2)));
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), channel | 0x01000000);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(8), ++frameId);
        await stream.WriteAsync(head, token);
        await stream.WriteAsync(json, token);
        if (!data.IsEmpty)
        {
            await stream.WriteAsync("\n\n"u8.ToArray(), token);
            await stream.WriteAsync(data, token);
        }
    }

    private async Task<byte[]> ReadFrameAsync(int channel, CancellationToken token)
    {
        byte[] head = new byte[16];
        await stream.ReadExactlyAsync(head, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(head);
        // X2D replies vary byte 7 even for the same RPC. Validate the subchannel and magic in bytes 4–6.
        int receivedChannel = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4)) & 0x00FFFFFF;
        if (length is < 0 or > 4 * 1024 * 1024 || receivedChannel != channel)
            throw new IOException("文件服务返回无效帧。");
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    private Task RequestAsync(int command, JsonObject request, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var message = new JsonObject { ["mtype"] = 12289, ["cmdtype"] = command, ["sequence"] = sequence, ["req"] = request };
        return WriteFrameAsync(Control, Encoding.UTF8.GetBytes(message.ToJsonString()), data, token);
    }

    private sealed record Response(int Result, JsonElement Reply, ReadOnlyMemory<byte> Data);

    private async Task<Response> ResponseAsync(int command, CancellationToken token)
    {
        byte[] payload = await ReadFrameAsync(Control, token);
        int split = payload.AsSpan().IndexOf("\n\n"u8);
        using var doc = JsonDocument.Parse(payload.AsMemory(0, split < 0 ? payload.Length : split), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (Int(root, "sequence") != sequence || Int(root, "cmdtype") != command || Int(root, "mtype") != 12289)
            throw new IOException("文件回执与当前请求不匹配。");
        return new(Int(root, "result"), root.TryGetProperty("reply", out var reply) ? reply.Clone() : default,
            split < 0 ? default : payload.AsMemory(split + 2));
    }

    internal async Task<JsonElement> AbilityAsync(CancellationToken token)
    {
        sequence++;
        await RequestAsync(7, new() { ["api_version"] = 3, ["peer"] = "studio", ["peer_t"] = 3 }, default, token);
        var response = await ResponseAsync(7, token);
        if (response.Result != 0) throw new IOException("文件服务拒绝查询存储能力。");
        return response.Reply;
    }

    private static int Int(JsonElement obj, string name) => obj.GetProperty(name).GetInt32();

    // MD5 is mandatory on this wire. File equality uses an independent SHA-256 of every downloaded byte.
    internal async Task<string?> DownloadAsync(string path, string? projectMember, MemoryStream? destination, CancellationToken token)
    {
        await RequestDownloadAsync(path, projectMember, token);
        using var md5 = WireDigest();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool memberConfirmed = projectMember is null;
        long offset = 0;
        long? total = null;
        while (true)
        {
            var frame = await ResponseAsync(4, token);
            if (Missing(frame, path, offset, projectMember)) return null;
            if (frame.Result is not (0 or 1)) throw new IOException($"设备拒绝按路径读取文件（{frame.Result}）。");
            if (frame.Reply.TryGetProperty("mem_dl_param_size", out var size))
            {
                CheckMemberHeader(frame, size.GetInt32(), memberConfirmed, offset);
                memberConfirmed = true;
                continue;
            }
            if (!memberConfirmed) throw new IOException("未收到当前工程文件的确认回复。");
            long length = frame.Reply.GetProperty("total").GetInt64();
            total ??= length;
            CheckFragment(frame, offset, length, total.Value, destination is not null);
            md5.AppendData(frame.Data.Span);
            sha.AppendData(frame.Data.Span);
            destination?.Write(frame.Data.Span);
            offset += frame.Data.Length;
            if (frame.Result == 0)
            {
                CheckDownloadDigest(frame, md5, offset, total.Value);
                return Convert.ToHexString(sha.GetHashAndReset());
            }
        }
    }

    private Task RequestDownloadAsync(string path, string? projectMember, CancellationToken token)
    {
        sequence++;
        JsonObject request = new() { ["path"] = path, ["offset"] = 0 };
        byte[] blob = [];
        if (projectMember is not null)
        {
            var member = new JsonObject { ["command"] = "get_project_file", ["file_rel_path"] = projectMember,
                ["peer_host"] = "studio", ["sequence_id"] = sequence, ["version"] = 1 };
            blob = Encoding.UTF8.GetBytes(member.ToJsonString());
            request["mem_dl_param_size"] = blob.Length;
        }
        return RequestAsync(4, request, blob, token);
    }

    private static void CheckDownloadDigest(Response frame, IncrementalHash md5, long received, long total)
    {
        if (received != total || !string.Equals(Convert.ToHexString(md5.GetHashAndReset()), frame.Reply.GetProperty("file_md5").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("文件传输完整性校验失败。");
    }

    private static void CheckFragment(Response frame, long offset, long length, long total, bool inMemory)
    {
        if (length != total || frame.Reply.GetProperty("offset").GetInt64() != offset || Int(frame.Reply, "size") != frame.Data.Length
            || offset + frame.Data.Length > length || (inMemory && length > 16 * 1024 * 1024))
            throw new IOException("文件分片长度或偏移不一致。");
    }

    private static bool Missing(Response frame, string path, long offset, string? projectMember) =>
        frame.Result == 15 && offset == 0 && projectMember is null && frame.Reply.ValueKind == JsonValueKind.Object
        && frame.Reply.TryGetProperty("file", out var missing) && missing.GetString() == path;

    private static void CheckMemberHeader(Response frame, int size, bool confirmed, long offset)
    {
        if (confirmed || offset != 0) throw new IOException("工程文件回复与本次请求不匹配。");
        if (frame.Result != 1 || size != frame.Data.Length) throw new IOException("设备工程文件头无效。");
        using var doc = JsonDocument.Parse(frame.Data);
        if (Int(doc.RootElement, "result") != 0) throw new IOException("设备未提供所需工程文件。");
    }

#pragma warning disable CA5351, S4790 // The printer's file-transfer protocol requires a whole-file MD5 on the terminal fragment.
    private static IncrementalHash WireDigest() => IncrementalHash.CreateHash(HashAlgorithmName.MD5);
#pragma warning restore CA5351, S4790

    internal async Task UploadAsync(Stream source, string storage, string name, CancellationToken token)
    {
        sequence++;
        await RequestAsync(5, new() { ["type"] = "model", ["storage"] = storage, ["path"] = name, ["total"] = source.Length }, default, token);
        var init = await ResponseAsync(5, token);
        if (init.Result == 19) throw new StoragePathOccupiedException(name);
        CheckUploadResult(init.Result);
        if (init.Result != 1 || Int(init.Reply, "offset") != 0) throw new IOException("设备未接受新文件，请核对存储权限及空间。");
        int kib = Int(init.Reply, "chunk_size");
        if (kib is <= 0 or > 1024 || source.Length <= 0) throw new IOException("无效的文件或分片大小。");
        byte[] buffer = new byte[kib * 1024];
        using var digest = WireDigest();
        int part = 0;
        while (source.Position < source.Length)
        {
            long offset = source.Position;
            int size = (int)Math.Min(buffer.Length, source.Length - offset);
            await source.ReadExactlyAsync(buffer.AsMemory(0, size), token);
            digest.AppendData(buffer.AsSpan(0, size));
            JsonObject fragment = new() { ["frag_id"] = part++, ["offset"] = offset, ["size"] = size };
            if (source.Position == source.Length) fragment["file_md5"] = Convert.ToHexStringLower(digest.GetHashAndReset());
            await RequestAsync(5, fragment, buffer.AsMemory(0, size), token);
        }
        int result = (await ResponseAsync(5, token)).Result;
        CheckUploadResult(result);
        if (result != 0) throw new IOException("文件上传未收到成功回执。");
    }

    private static void CheckUploadResult(int result)
    {
        // Only terminal file-service error codes are conclusive. CONTINUE and unrecognized replies are not.
        if (result is (>= 2 and <= 6) or (>= 10 and <= 25)) throw new UploadRejectedException(result);
    }

    public ValueTask DisposeAsync() => CloseAsync(stream);

    private static async ValueTask CloseAsync(Stream transport)
    {
        try
        {
            if (transport is SslStream { IsAuthenticated: true } tls)
                await tls.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            // A disconnected peer may not accept close_notify. Preserve the original operation's outcome.
        }
        finally
        {
            await transport.DisposeAsync();
        }
    }
}
