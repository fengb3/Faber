using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Faber.Tests;

internal sealed class RtspPrinter : IAsyncDisposable
{
    public const string Serial = "01P00A000000001";
    public const string Code = "fake-code";
    public static readonly byte[] FirstPacket = [128, 226, 0, 1, 0, 0, 0, 1, 0, 0, 0, 2, 101, 1];
    public static readonly byte[] SecondPacket = [128, 226, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 65, 2];

    private readonly string scenario;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 certificate;
    private readonly CancellationTokenSource stop = new();
    private readonly Task serve;
    private readonly SemaphoreSlim probes = new(0);
    private int probeCount;
    private int nonceCount;
    private uint? receiver;
    private uint reportCount;

    public X509Certificate2 Root { get; } = BrokerPrinter.CreateRoot();
    public int Port { get; }
    // With unread packets the peer can reset TCP before we see its best-effort TEARDOWN.
    public Task ConnectionClosed => serve;
    public int AuthenticatedDescribeCount { get; private set; }
    public bool SentSecret { get; private set; }
    public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource EarlyPacket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ConfirmPlay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Disconnect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task WaitForKeepAliveAsync(CancellationToken token) => probes.WaitAsync(token);
    public TaskCompletionSource Teardown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RtspPrinter(string scenario = "", X509Certificate2? issuer = null)
    {
        this.scenario = scenario;
        certificate = BrokerPrinter.IssuePrinterCertificate(Serial, issuer ?? Root);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        serve = ServeAsync(stop.Token);
    }

    private async Task ServeAsync(CancellationToken token)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            await using var stream = new SslStream(client.GetStream());
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            // Latin1 maps one byte to one character, including binary interleaved reports.
            using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var first = new char[1];
            while (await reader.ReadAsync(first, token) != 0)
            {
                if (first[0] == '$')
                {
                    await AcceptReportAsync(reader, stream, token);
                    continue;
                }
                var request = first[0] + await reader.ReadLineAsync(token);
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                {
                    var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
                    headers.Add(parts[0], parts[1]);
                }

                token.ThrowIfCancellationRequested();
                RequestReceived.TrySetResult();
                await ReplyAsync(stream, request, headers, token);
                if (scenario == "raw" && request.StartsWith("TEARDOWN ", StringComparison.Ordinal))
                {
                    // Confirm TLS shutdown independently of the RTSP TEARDOWN request.
                    await stream.CopyToAsync(Stream.Null, token);
                    return;
                }
                if (request.StartsWith("PLAY ", StringComparison.Ordinal) && scenario == "disconnect")
                {
                    // Wait until PLAY reached the client, then interrupt the active read explicitly.
                    await Disconnect.Task.WaitAsync(token);
                    client.Client.LingerState = new LingerOption(true, 0);
                    client.Client.Close(0);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException)
        {
            // The client closes the transport without waiting for a reply on failure or teardown.
        }
    }

    private async Task ReplyAsync(SslStream stream, string request, Dictionary<string, string> headers, CancellationToken token)
    {
        var parts = request.Split(' ');
        var method = parts[0];
        var url = parts[1];
        SentSecret |= request.Contains(Code, StringComparison.Ordinal) || request.Contains('@')
            || headers.Values.Any(value => value.Contains(Code, StringComparison.Ordinal));
        Assert.Equal($"rtsps://127.0.0.1:{Port}/streaming/live/1" + (method == "SETUP" ? "/trackID=2" : ""), url);
        var sequence = headers["CSeq"];
        if (scenario == "silent")
            await Task.Delay(Timeout.Infinite, token);

        if (method == "OPTIONS")
        {
            Assert.False(headers.ContainsKey("Authorization"));
            await SendAsync(stream, $"RTSP/1.0 200 OK\r\nCSeq: {sequence}\r\n\r\n", token);
            return;
        }

        var auth = headers.GetValueOrDefault("Authorization");
        if (method == "DESCRIBE" && auth != null)
            AuthenticatedDescribeCount++;
        if (auth == null || !Authenticated(auth, method, url))
        {
            var challenge = scenario switch
            {
                "basic" => "Basic realm=\"camera\"",
                "legacy" => "Digest realm=\"camera\", nonce=\"test-nonce\"",
                "auth-int" => "Digest realm=\"camera\", nonce=\"test-nonce\", qop=\"auth-int\"",
                _ => "Digest realm=\"camera\", nonce=\"test-nonce\", algorithm=MD5, qop=\"auth-int,auth\", opaque=\"echo\"",
            };
            await SendAsync(stream, $"RTSP/1.0 401 {Code}\r\nCSeq: {sequence}\r\nWWW-Authenticate: {challenge}\r\nContent-Length: {Code.Length}\r\n\r\n{Code}", token);
            return;
        }

        await RespondAuthenticatedAsync(stream, method, headers, token);
    }

    private bool Authenticated(string value, string method, string url)
    {
        Assert.StartsWith("Digest ", value, StringComparison.Ordinal);
        var fields = value[7..].Split(',').Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
            .ToDictionary(pair => pair[0], pair => pair[1].Trim('"'), StringComparer.OrdinalIgnoreCase);
        Assert.Equal("bblp", fields["username"]);
        Assert.Equal("camera", fields["realm"]);
        Assert.Equal("test-nonce", fields["nonce"]);
        Assert.Equal(url, fields["uri"]);
        var middle = "test-nonce";
        // The legacy server accepts only quoted parameter values in a Digest response.
        if (scenario == "legacy")
        {
            Assert.False(fields.ContainsKey("algorithm"));
        }
        else
        {
            Assert.Equal("MD5", fields["algorithm"]);
            Assert.Equal("auth", fields["qop"]);
            Assert.Equal("echo", fields["opaque"]);
            Assert.Equal((++nonceCount).ToString("x8", CultureInfo.InvariantCulture), fields["nc"]);
            Assert.NotEmpty(fields["cnonce"]);
            middle += $":{fields["nc"]}:{fields["cnonce"]}:auth";
        }

        return fields["response"] == Hash($"{Hash($"bblp:camera:{Code}")}:{middle}:{Hash($"{method}:{url}")}");
    }

#pragma warning disable CA5351 // Reproduce the printer's legacy Digest protocol in this loopback peer.
    private static string Hash(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes(text)));
#pragma warning restore CA5351

    private async Task RespondAuthenticatedAsync(SslStream stream, string method, Dictionary<string, string> headers, CancellationToken token)
    {
        var sequence = scenario == "cseq" ? "999" : headers["CSeq"];
        var reply = $"RTSP/1.0 200 OK\r\nCSeq: {sequence}\r\n";
        const string session = "Session: test-session\r\n";
        switch (method)
        {
            case "DESCRIBE":
                Assert.Equal("application/sdp", headers["Accept"]);
                await SendAsync(stream, Describe(reply, sequence), token);
                break;
            case "SETUP":
                Assert.Contains("RTP/AVP/TCP", headers["Transport"]);
                var channels = scenario == "bad-channels" ? "4-4" : "4-5";
                var timeout = scenario switch
                {
                    "keepalive" or "missed-keepalive" or "raw-keepalive" or "raw-skipped-keepalive" or "raw-backlog" => 6,
                    "rtcp" => 8,
                    _ => 60,
                };
                var id = scenario == "no-session" ? "" : "test-session";
                await SendAsync(stream, reply + $"Session: {id};timeout={timeout}\r\nTransport: RTP/AVP/TCP;unicast;interleaved={channels}\r\n\r\n", token);
                break;
            case "PLAY":
                Assert.Equal("test-session", headers["Session"]);
                await PlayAsync(stream, reply, sequence, token);
                break;
            case "GET_PARAMETER":
                Assert.Equal("test-session", headers["Session"]);
                await ReplyToKeepAliveAsync(stream, reply + session, token);
                break;
            case "TEARDOWN":
                Assert.Equal("test-session", headers["Session"]);
                Teardown.SetResult();
                break;
            default:
                Assert.Fail("Unexpected RTSP method.");
                break;
        }
    }

    private async Task ReplyToKeepAliveAsync(SslStream stream, string reply, CancellationToken token)
    {
        bool first = ++probeCount == 1;
        probes.Release();
        if (scenario == "missed-keepalive" || (first && scenario == "raw-skipped-keepalive"))
            return;
        if (first && scenario == "raw-backlog")
        {
            for (byte frame = 2; frame <= 4; frame++)
                await SendDeltaAsync(stream, frame, token);
        }
        await SendAsync(stream, reply + "Content-Length: 2\r\n\r\nok", token);
        if (scenario == "raw-backlog")
        {
            if (probeCount == 9)
                await SendDeltaAsync(stream, 5, token);
        }
        else if (scenario != "rtcp" && !(first && scenario == "raw-keepalive"))
            await PacketAsync(stream, 4, SecondPacket, token);
    }

    private static Task SendDeltaAsync(SslStream stream, byte frame, CancellationToken token)
    {
        var packet = (byte[])SecondPacket.Clone();
        packet[3] = packet[7] = packet[^1] = frame;
        return PacketAsync(stream, 4, packet, token);
    }

    private string Describe(string reply, string sequence)
    {
        var control = scenario switch
        {
            "other-host" => $"rtsps://example.invalid:{Port}/trackID=2",
            "absolute" => $"rtsp://127.0.0.1:{Port}/streaming/live/1/trackID=2",
            "user-info" => $"rtsps://user:{Code}@127.0.0.1:{Port}/trackID=2",
            _ => "trackID=2",
        };
        var parameters = scenario switch
        {
            "absolute" or "no-params" => "",
            "bad-sprop" => "; sprop-parameter-sets=ZQEC",
            _ => "; sprop-parameter-sets=ZwEC,aAME",
        };
        var codec = scenario == "unsupported-codec" ? "H265" : "H264";
        var sdp = "v=0\r\na=control:*\r\nm=audio 0 RTP/AVP 96\r\na=control:trackID=1\r\na=rtpmap:96 PCMU/8000\r\n"
            + $"m=video 0 RTP/AVP 98\r\na=control:{control}\r\na=rtpmap:98 {codec}/90000\r\n"
            + $"a=fmtp:98 packetization-mode=1{parameters}\r\n";

        return scenario switch
        {
            "redirect" => $"RTSP/1.0 302 {Code}\r\nCSeq: {sequence}\r\nLocation: rtsps://example.invalid/\r\n\r\n",
            "long-header" => reply + "X-Test: " + new string('a', 32768) + "\r\n\r\n",
            "long-sdp" => reply + "Content-Length: 262145\r\n\r\n",
            "other-location" => reply + $"Content-Location: rtsps://example.invalid/\r\nContent-Length: {sdp.Length}\r\n\r\n{sdp}",
            "other-base" => reply + $"Content-Base: rtsps://example.invalid/\r\nContent-Length: {sdp.Length}\r\n\r\n{sdp}",
            _ => reply + $"Content-Type: application/sdp\r\nContent-Length: {sdp.Length}\r\n\r\n{sdp}",
        };
    }

    private async Task PlayAsync(SslStream stream, string reply, string sequence, CancellationToken token)
    {
        if (scenario == "early-overflow")
        {
            var data = new byte[ushort.MaxValue];
            for (var i = 0; i < 129; i++)
                await PacketAsync(stream, 4, data, token);
        }
        if (scenario is "raw" or "raw-keepalive" or "raw-skipped-keepalive" or "raw-backlog" or "auth" or "legacy" or "no-params" or "rejected-play")
        {
            await PacketAsync(stream, 5, [128, 200, 0, 0], token);
            // A first IDR slice starts with first_mb_in_slice = 0.
            await PacketAsync(stream, 4, scenario.StartsWith("raw", StringComparison.Ordinal) ? [.. FirstPacket[..^1], 0x88] : FirstPacket, token);
            EarlyPacket.SetResult();
            if (scenario != "rejected-play")
                await ConfirmPlay.Task.WaitAsync(token);
        }

        var session = scenario == "wrong-session" ? "different" : "test-session";
        if (scenario == "rejected-play")
            reply = $"RTSP/1.0 455 {Code}\r\nCSeq: {sequence}\r\n";
        await SendAsync(stream, reply + $"Session: {session}\r\n\r\n", token);
        if (scenario == "rtcp")
            await PacketAsync(stream, 4, FirstPacket, token);
        if (scenario is "raw" or "auth" or "legacy" or "no-params")
        {
            await PacketAsync(stream, 5, [128, 200, 0, 0], token);
            await PacketAsync(stream, 4, SecondPacket, token);
        }
    }

    private async Task AcceptReportAsync(StreamReader reader, SslStream stream, CancellationToken token)
    {
        var header = new char[3];
        Assert.Equal(header.Length, await reader.ReadBlockAsync(header, token));
        Assert.Equal(5, (int)header[0]);
        var body = new char[(header[1] << 8) | header[2]];
        Assert.Equal(body.Length, await reader.ReadBlockAsync(body, token));
        if (scenario != "rtcp")
            return;
        var report = Encoding.Latin1.GetBytes(body);
        Assert.Equal<byte>([0x81, 201, 0, 7], report[..4]);
        receiver ??= BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(4));
        Assert.Equal(receiver, BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(8)));
        Assert.Equal(++reportCount, BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(16)));
        Assert.Equal<byte>([0x81, 202], report[32..34]);
        Assert.Equal(report.Length - 32, 4 * (1 + BinaryPrimitives.ReadUInt16BigEndian(report.AsSpan(34))));
        Assert.Equal(receiver, BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(36)));
        Assert.Equal(1, report[40]);
        Assert.InRange(report[41], 1, report.Length - 43);
        Assert.Equal(0, report[42 + report[41]]);
        var name = Encoding.ASCII.GetString(report, 42, report[41]);
        Assert.DoesNotContain(Serial, name);
        Assert.DoesNotContain(Code, name);
        var next = (byte[])SecondPacket.Clone();
        next[3] = (byte)(reportCount + 1);
        await PacketAsync(stream, 4, next, token);
    }

    private static ValueTask SendAsync(SslStream stream, string text, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text), token);

    private static async Task PacketAsync(SslStream stream, byte channel, byte[] packet, CancellationToken token)
    {
        await stream.WriteAsync(new byte[] { 36, channel, (byte)(packet.Length >> 8), (byte)packet.Length }, token);
        await stream.WriteAsync(packet, token);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Dispose();
        try
        {
            await serve;
        }
        finally
        {
            probes.Dispose();
            stop.Dispose();
            certificate.Dispose();
            Root.Dispose();
        }
    }
}

internal sealed class RtspClock : TimeProvider
{
    private readonly List<ClockTimer> timers = [];
    private readonly Lock gate = new();
    private long ticks;
    private int mediaReads;

    public Action? OnFeedbackTimerDisposed { get; init; }
    public TaskCompletionSource ReadingMedia { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public TaskCompletionSource FirstVideoArrival { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref ticks));

    public override long GetTimestamp()
    {
        // The receiver records the first RTP arrival before the delayed PLAY response.
        var now = Interlocked.Read(ref ticks);
        FirstVideoArrival.TrySetResult();
        return now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(callback, state, period == TimeSpan.FromSeconds(2) ? OnFeedbackTimerDisposed : null);
        timer.Change(dueTime, period);
        lock (gate)
        {
            timers.Add(timer);
            if (ticks != 0 && dueTime == TimeSpan.FromSeconds(20) && ++mediaReads == 3)
                ReadingMedia.TrySetResult();
        }
        return timer;
    }

    public void Advance(TimeSpan elapsed)
    {
        ClockTimer[] pending;
        lock (gate)
        {
            Interlocked.Add(ref ticks, elapsed.Ticks);
            pending = timers.ToArray();
        }
        foreach (var timer in pending)
            timer.Advance(elapsed);
    }

    private sealed class ClockTimer(TimerCallback callback, object? state, Action? onDispose) : ITimer
    {
        private readonly Lock gate = new();
        private Action? disposeCallback = onDispose;
        private TimeSpan remaining;
        private TimeSpan interval;

        public void Advance(TimeSpan elapsed)
        {
            lock (gate)
            {
                if (remaining == Timeout.InfiniteTimeSpan || (remaining -= elapsed) > TimeSpan.Zero)
                    return;
                remaining = interval;
            }
            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                remaining = dueTime;
                interval = period;
            }
            return true;
        }

        public void Dispose()
        {
            Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Interlocked.Exchange(ref disposeCallback, null)?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
