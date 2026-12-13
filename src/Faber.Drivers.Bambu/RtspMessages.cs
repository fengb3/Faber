using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Faber.Drivers.Bambu;

internal sealed record RtspPacket(byte Channel, byte[] Data, DateTimeOffset ReceivedAt) : RtspMessage;

internal sealed record RtspResponse(int Status, Dictionary<string, string> Headers, string Body) : RtspMessage
{
    public string? SessionId => Headers.GetValueOrDefault("Session")?.Split(';', 2)[0].Trim();

    public void CheckSequence(int sequence)
    {
        if (RtspMessage.Number(Headers.GetValueOrDefault("CSeq")) != sequence)
            throw new InvalidDataException("打印机相机响应的 CSeq 不匹配。");
    }

    public void CheckStatus(string method, string? session)
    {
        if (Status is 401 or 403)
            throw new InvalidDataException($"打印机相机认证失败（{method}，{Status}）。请核对机身显示的局域网访问码和实况权限。");
        if (Status is >= 300 and < 400)
            throw new InvalidDataException("打印机相机返回了重定向，已停止连接。");
        if (Status != 200)
            throw new InvalidDataException($"打印机相机拒绝了 {method} 请求。请检查局域网实况设置。");
        if (session != null && (method == "PLAY" || SessionId != null) && SessionId != session)
            throw new InvalidDataException("打印机相机会话不匹配。");
    }

    public (byte Rtp, byte Rtcp) GetChannels()
    {
        var fields = Headers.GetValueOrDefault("Transport")?.Split(';', StringSplitOptions.TrimEntries);
        if (fields == null || !fields[0].Equals("RTP/AVP/TCP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("打印机相机不支持 TCP 交错传输。");

        var pair = Option(fields, "interleaved")?.Split('-');
        if (pair is not { Length: 2 }
            || !byte.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var rtp)
            || !byte.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rtcp)
            || rtp == rtcp)
            throw new InvalidDataException("打印机相机的交错通道无效。");
        return (rtp, rtcp);
    }

    public TimeSpan GetKeepAliveInterval()
    {
        var timeout = Option(Headers["Session"].Split(';', StringSplitOptions.TrimEntries), "timeout");
        var seconds = timeout == null ? 60 : RtspMessage.Number(timeout);
        if (seconds <= 0)
            throw new InvalidDataException("打印机相机会话超时设置无效。");
        return TimeSpan.FromSeconds(Math.Min(seconds, 60) / 2.0);
    }

    public static string? Option(string[] fields, string name)
    {
        string? result = null;
        foreach (var field in fields)
        {
            if (!field.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                continue;
            if (result != null)
                throw new InvalidDataException("打印机相机响应含有重复参数。");
            result = field[(name.Length + 1)..];
        }
        return result;
    }
}

internal abstract record RtspMessage
{
    private const int HeaderLimit = 32 * 1024;
    private const int BodyLimit = 256 * 1024;

    public static int Number(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;

    // Both a '$' interleaved frame header and the RTSP response prefix take four bytes.
    public static async ValueTask<RtspMessage> ReadAsync(
        Stream input, byte[] prefix, TimeProvider clock, CancellationToken token)
    {
        await input.ReadExactlyAsync(prefix, token);
        if (prefix[0] == '$')
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(prefix.AsSpan(2));
            if (length == 0)
                throw new InvalidDataException("打印机相机返回了空的数据包。");
            var packet = new byte[length];
            await input.ReadExactlyAsync(packet, token);
            return new RtspPacket(prefix[1], packet, clock.GetUtcNow());
        }

        if (!prefix.AsSpan().SequenceEqual("RTSP"u8))
            throw new InvalidDataException("打印机相机返回了无效的 RTSP 响应。");
        var lines = await ReadHeaderAsync(input, token);
        var status = lines[0].Split(' ', 3);
        if (status.Length < 2 || status[0] != "RTSP/1.0" || status[1].Length != 3)
            throw new InvalidDataException("打印机相机返回了无效的 RTSP 状态行。");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.AsSpan(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim()))
                throw new InvalidDataException("打印机相机返回了无效的 RTSP 响应头。");
        }

        var size = Number(headers.GetValueOrDefault("Content-Length", "0"));
        if (size is < 0 or > BodyLimit)
            throw new InvalidDataException("打印机相机的响应长度无效或超过 256 KiB。");
        var body = new byte[size];
        await input.ReadExactlyAsync(body, token);
        return new RtspResponse(Number(status[1]), headers, Encoding.ASCII.GetString(body));
    }

    private static async Task<string[]> ReadHeaderAsync(Stream input, CancellationToken token)
    {
        var header = new byte[HeaderLimit];
        "RTSP"u8.CopyTo(header);
        for (var length = 5; length <= HeaderLimit; length++)
        {
            await input.ReadExactlyAsync(header.AsMemory(length - 1, 1), token);
            if (header.AsSpan(length - 4, 4).SequenceEqual("\r\n\r\n"u8))
                return Encoding.ASCII.GetString(header, 0, length - 4).Split("\r\n");
        }
        throw new InvalidDataException("打印机相机响应头超过 32 KiB。");
    }
}

internal sealed record RtspTrack(Uri Target, int PayloadType, byte[][] ParameterSets)
{
    public static RtspTrack Select(RtspResponse response, Uri source)
    {
        var baseAddress = source;
        if (response.Headers.GetValueOrDefault("Content-Location") is { } location)
            baseAddress = Resolve(source, location);
        if (response.Headers.GetValueOrDefault("Content-Base") is { } address)
            baseAddress = Resolve(source, address);

        var sdp = response.Body.Replace("\r\n", "\n", StringComparison.Ordinal);
        var sections = ("\n" + sdp).Split("\nm=", StringSplitOptions.None);
        RtspTrack? track = null;
        foreach (var section in sections)
        {
            var lines = section.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var control = ControlAddress(lines, baseAddress);
            if (track == null && lines.Length != 0 && lines[0].StartsWith("video ", StringComparison.Ordinal))
                track = Video(lines, control);
        }
        return track ?? throw new InvalidDataException("打印机相机未提供可用的 H.264 视频轨道。");
    }

    private static RtspTrack? Video(string[] lines, Uri? target)
    {
        var media = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (media.Length < 4 || media[2] != "RTP/AVP" || target == null)
            return null;

        var types = media.Skip(3).Select(RtspMessage.Number).ToHashSet();
        foreach (var line in lines)
        {
            if (!line.StartsWith("a=rtpmap:", StringComparison.Ordinal))
                continue;
            var mapping = line[9..].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (mapping.Length != 2 || !mapping[1].Equals("H264/90000", StringComparison.OrdinalIgnoreCase))
                continue;
            var type = RtspMessage.Number(mapping[0]);
            if (type is >= 0 and <= 127 && types.Contains(type))
                return new RtspTrack(target, type, DecodeParameters(lines, type));
        }
        return null;
    }

    private static byte[][] DecodeParameters(string[] lines, int type)
    {
        var prefix = $"a=fmtp:{type} ";
        var format = Array.Find(lines, line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (format == null)
            return [];

        var parameters = RtspResponse.Option(format[prefix.Length..].Split(';', StringSplitOptions.TrimEntries), "sprop-parameter-sets");
        if (parameters == null)
            return [];

        var sets = parameters.Split(',').Select(Convert.FromBase64String).ToArray();
        if (sets.Any(set => set.Length < 2 || (set[0] & 0x9f) is not (7 or 8)))
            throw new InvalidDataException("打印机相机提供的 H.264 参数集无效。");
        return sets;
    }

    private static Uri? ControlAddress(string[] lines, Uri baseAddress)
    {
        Uri? control = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith("a=control:", StringComparison.Ordinal))
                continue;
            if (control != null)
                throw new InvalidDataException("打印机相机提供了重复的控制地址。");
            control = line == "a=control:*" ? baseAddress : Resolve(baseAddress, line[10..]);
        }
        return control;
    }

    // X2D can advertise its secure Content-Base without the implicit 322 port.
    private static bool HasSamePort(Uri source, Uri target) => target.Port == source.Port
        || (target.Scheme == "rtsps" && target.IsDefaultPort && source.Port == BambuRtspSession.DefaultPort);

    private static Uri Resolve(Uri source, string address)
    {
        var directory = source.AbsoluteUri.TrimEnd('/') + "/";
        if (address.Length == 0 || address.Any(char.IsControl)
            || !Uri.TryCreate(new Uri(directory), address, out var target)
            || target.Scheme is not ("rtsp" or "rtsps") || !HasSamePort(source, target)
            || !target.Host.Equals(source.Host, StringComparison.OrdinalIgnoreCase)
            || target.UserInfo.Length != 0 || target.Fragment.Length != 0)
            throw new InvalidDataException("打印机相机的控制地址无效或不属于已登记的设备。");

        // A printer may advertise an rtsp:// control URI. Always keep the original TLS authority.
        return new Uri(source.GetLeftPart(UriPartial.Authority) + target.PathAndQuery);
    }
}
