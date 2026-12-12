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
    private int nonceCount;

    public X509Certificate2 Root { get; } = BrokerPrinter.CreateRoot();
    public int Port { get; }
    public int AuthenticatedDescribeCount { get; private set; }
    public bool SentSecret { get; private set; }
    public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource EarlyPacket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ConfirmPlay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource KeepAlive { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Teardown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RtspPrinter(string scenario = "")
    {
        this.scenario = scenario;
        certificate = BrokerPrinter.IssuePrinterCertificate(Serial, Root);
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
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(token) is { } request)
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                {
                    var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
                    headers.Add(parts[0], parts[1]);
                }

                token.ThrowIfCancellationRequested();
                RequestReceived.TrySetResult();
                await ReplyAsync(stream, request, headers, token);
                if (request.StartsWith("PLAY ", StringComparison.Ordinal) && scenario == "disconnect")
                    return;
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
        if (scenario != "legacy")
        {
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
                var timeout = scenario is "keepalive" or "missed-keepalive" ? 6 : 60;
                var id = scenario == "no-session" ? "" : "test-session";
                await SendAsync(stream, reply + $"Session: {id};timeout={timeout}\r\nTransport: RTP/AVP/TCP;unicast;interleaved={channels}\r\n\r\n", token);
                break;
            case "PLAY":
                Assert.Equal("test-session", headers["Session"]);
                await PlayAsync(stream, reply, sequence, token);
                break;
            case "GET_PARAMETER":
                Assert.Equal("test-session", headers["Session"]);
                KeepAlive.TrySetResult();
                if (scenario == "missed-keepalive")
                    return;
                await SendAsync(stream, reply + session + "Content-Length: 2\r\n\r\nok", token);
                await PacketAsync(stream, 4, SecondPacket, token);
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
            "absolute" => "",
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
        if (scenario is "auth" or "legacy" or "rejected-play")
        {
            await PacketAsync(stream, 5, [128, 200, 0, 0], token);
            await PacketAsync(stream, 4, FirstPacket, token);
            EarlyPacket.SetResult();
            if (scenario != "rejected-play")
                await ConfirmPlay.Task.WaitAsync(token);
        }

        var session = scenario == "wrong-session" ? "different" : "test-session";
        if (scenario == "rejected-play")
            reply = $"RTSP/1.0 455 {Code}\r\nCSeq: {sequence}\r\n";
        await SendAsync(stream, reply + $"Session: {session}\r\n\r\n", token);
        if (scenario is "auth" or "legacy")
        {
            await PacketAsync(stream, 5, [128, 200, 0, 0], token);
            await PacketAsync(stream, 4, SecondPacket, token);
        }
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
            stop.Dispose();
            certificate.Dispose();
            Root.Dispose();
        }
    }
}

internal sealed class RtspClock : TimeProvider
{
    private readonly List<ClockTimer> timers = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(callback, state);
        timer.Change(dueTime, period);
        timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan elapsed)
    {
        foreach (var timer in timers.ToArray())
            timer.Advance(elapsed);
    }

    private sealed class ClockTimer(TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan remaining;
        private TimeSpan interval;

        public void Advance(TimeSpan elapsed)
        {
            if (remaining == Timeout.InfiniteTimeSpan || (remaining -= elapsed) > TimeSpan.Zero)
                return;
            remaining = interval;
            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            remaining = dueTime;
            interval = period;
            return true;
        }

        public void Dispose() => remaining = Timeout.InfiniteTimeSpan;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
