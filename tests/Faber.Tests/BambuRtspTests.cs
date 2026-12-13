using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Faber.Drivers.Bambu;

namespace Faber.Tests;

public sealed class BambuRtspTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(12);

    [Theory]
    [InlineData("auth")]
    [InlineData("legacy")]
    public async Task Authenticates_on_one_tls_connection_and_returns_only_negotiated_video_after_play(string challenge)
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter(challenge);
        var open = OpenAsync(server, deadline.Token);
        if (await Task.WhenAny(open, server.EarlyPacket.Task).WaitAsync(deadline.Token) == open)
            await open;
        Assert.False(open.IsCompleted);
        server.ConfirmPlay.SetResult();
        await using (var session = await open)
        {
            Assert.Equal(1, server.AuthenticatedDescribeCount);
            Assert.Equal(98, session.PayloadType);
            Assert.Equal<byte[][]>([[0x67, 1, 2], [0x68, 3, 4]], session.ParameterSets);
            Assert.Equal(RtspPrinter.FirstPacket, (await session.ReadRtpAsync(deadline.Token)).Data);
            Assert.Equal(RtspPrinter.SecondPacket, (await session.ReadRtpAsync(deadline.Token)).Data);
        }

        await server.Teardown.Task.WaitAsync(deadline.Token);
        Assert.False(server.SentSecret);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Certificate_failure_prevents_any_rtsp_request(bool wrongSerial)
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter();
        using var unrelated = BrokerPrinter.CreateRoot();
        var error = await Assert.ThrowsAsync<IOException>(() => BambuRtspSession.OpenAsync(
            "127.0.0.1", wrongSerial ? "different" : RtspPrinter.Serial, RtspPrinter.Code, server.Port,
            [wrongSerial ? server.Root : unrelated], deadline.Token));

        Assert.False(server.RequestReceived.Task.IsCompleted);
        Assert.Contains("证书", error.Message);
        AssertRedacted(error);
    }

    [Fact]
    public async Task Rejected_digest_has_only_one_authenticated_retry_and_does_not_disclose_the_failure_body()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter();
        var error = await Assert.ThrowsAsync<IOException>(() => BambuRtspSession.OpenAsync(
            "127.0.0.1", RtspPrinter.Serial, "bad-code", server.Port, [server.Root], deadline.Token));

        Assert.Equal(1, server.AuthenticatedDescribeCount);
        Assert.Contains("访问码", error.Message);
        Assert.DoesNotContain("bad-code", error.ToString());
        AssertRedacted(error);
    }

    [Theory]
    [InlineData("cseq", "CSeq")]
    [InlineData("other-host", "控制地址")]
    [InlineData("other-base", "控制地址")]
    [InlineData("other-location", "控制地址")]
    [InlineData("user-info", "控制地址")]
    [InlineData("bad-sprop", "参数集")]
    [InlineData("no-session", "会话")]
    [InlineData("early-overflow", "数据过多")]
    [InlineData("redirect", "重定向")]
    [InlineData("long-header", "响应头")]
    [InlineData("long-sdp", "长度")]
    [InlineData("unsupported-codec", "H.264")]
    [InlineData("bad-channels", "通道")]
    [InlineData("wrong-session", "会话")]
    [InlineData("rejected-play", "PLAY")]
    [InlineData("basic", "认证")]
    [InlineData("auth-int", "认证")]
    public async Task Rejects_invalid_handshake_without_returning_early_media(string fault, string diagnostic)
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter(fault);
        var error = await Assert.ThrowsAsync<IOException>(() => OpenAsync(server, deadline.Token));

        Assert.Contains(diagnostic, error.Message);
        AssertRedacted(error);
        Assert.False(server.SentSecret);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Silence_times_out_during_handshake_or_media_read(bool duringHandshake)
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter(duringHandshake ? "silent" : "no-media");
        var clock = new RtspClock();
        var open = OpenAsync(server, deadline.Token, clock);
        await server.RequestReceived.Task.WaitAsync(deadline.Token);
        await using var session = duringHandshake ? null : await open;
        Task pending = session is null ? open : session.ReadRtpAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(21));

        var error = await Assert.ThrowsAsync<TimeoutException>(() => pending);
        Assert.Contains("超时", error.Message);
        AssertRedacted(error);
    }

    [Fact]
    public async Task Sends_periodic_receiver_reports_on_the_negotiated_rtcp_channel()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("rtcp");
        var clock = new RtspClock();
        await using var session = await OpenAsync(server, deadline.Token, clock);
        Assert.Equal(RtspPrinter.FirstPacket, (await session.ReadRtpAsync(deadline.Token)).Data);

        for (var i = 0; i < 2; i++)
        {
            var next = session.ReadRtpAsync(deadline.Token);
            clock.Advance(TimeSpan.FromSeconds(2));
            var packet = await next;
            Assert.Equal(i + 2, packet.Data[3]);
            Assert.Equal(clock.GetUtcNow(), packet.ReceivedAt);
        }
        await server.KeepAlive.Task.WaitAsync(deadline.Token);
        await session.DisposeAsync();
        await server.Teardown.Task.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task Skips_authenticated_keepalive_response_then_reads_rtp()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("keepalive");
        var clock = new RtspClock();
        await using var session = await OpenAsync(server, deadline.Token, clock);
        var read = session.ReadRtpAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(RtspPrinter.SecondPacket, (await read).Data);
    }

    [Fact]
    public async Task Accepts_a_local_absolute_control_reference_and_in_band_parameter_sets()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("absolute");
        await using var session = await OpenAsync(server, deadline.Token);
        Assert.Empty(session.ParameterSets);
        Assert.Equal(98, session.PayloadType);
    }

    [Fact]
    public async Task Missing_keepalive_reply_ends_a_pending_read()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("missed-keepalive");
        var clock = new RtspClock();
        await using var session = await OpenAsync(server, deadline.Token, clock);
        var read = session.ReadRtpAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(3));
        await server.KeepAlive.Task.WaitAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(3));

        var error = await Assert.ThrowsAsync<IOException>(() => read);
        Assert.Contains("断开", error.Message);
        AssertRedacted(error);
    }

    [Fact]
    public async Task Resumed_reader_still_detects_an_unresponsive_peer()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("missed-keepalive");
        var clock = new RtspClock();
        await using var session = await OpenAsync(server, deadline.Token, clock);
        session.SetConsumerPaused(true);
        clock.Advance(TimeSpan.FromSeconds(3));
        await server.KeepAlive.Task.WaitAsync(deadline.Token);

        session.SetConsumerPaused(false);
        var read = session.ReadRtpAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(3));
        await server.SecondKeepAlive.Task.WaitAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(3));
        var error = await Assert.ThrowsAsync<IOException>(() => read);
        Assert.Contains("断开", error.Message);
    }

    [Fact]
    public async Task Disposing_twice_ends_the_pending_read_and_sends_one_teardown()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("no-media");
        var session = await OpenAsync(server, deadline.Token);
        var read = session.ReadRtpAsync(deadline.Token);
        await session.DisposeAsync();
        await session.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => read);
        await server.Teardown.Task.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task Caller_can_cancel_a_blocked_media_read()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("no-media");
        await using var session = await OpenAsync(server, deadline.Token);
        using var caller = new CancellationTokenSource(Limit);
        var read = session.ReadRtpAsync(caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    [Fact]
    public async Task Peer_disconnect_is_reported_without_server_details()
    {
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter("disconnect");
        await using var session = await OpenAsync(server, deadline.Token);
        var read = session.ReadRtpAsync(deadline.Token);
        server.Disconnect.SetResult();
        var error = await Assert.ThrowsAsync<IOException>(() => read);
        Assert.Contains("断开", error.Message);
        AssertRedacted(error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Supplied_intermediate_completes_chain_but_cannot_be_a_trust_anchor(bool trustedRoot)
    {
        using var root = BrokerPrinter.CreateRoot();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test issuer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.Create(root, now.AddHours(-2), now.AddHours(2), RandomNumberGenerator.GetBytes(16));
        using var issuer = certificate.CopyWithPrivateKey(key);
        using var deadline = new CancellationTokenSource(Limit);
        await using var server = new RtspPrinter(issuer: issuer);
        var open = BambuRtspSession.OpenAsync("127.0.0.1", RtspPrinter.Serial, RtspPrinter.Code, server.Port,
            [trustedRoot ? root : server.Root], deadline.Token, intermediates: [certificate]);
        if (trustedRoot)
        {
            await using var session = await open;
            Assert.True(server.RequestReceived.Task.IsCompleted);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => open);
            Assert.False(server.RequestReceived.Task.IsCompleted);
        }
    }

    [Theory]
    [InlineData("rtsps://printer.local/streaming/live/1/", true)]
    [InlineData("rtsps://printer.local:323/streaming/live/1/", false)]
    [InlineData("rtsps://other.local/streaming/live/1/", false)]
    [InlineData("rtsp://printer.local/streaming/live/1/", false)]
    public void CameraBaseMayOmitOnlyTheDefaultSecurePort(string address, bool accepted)
    {
        var source = new Uri("rtsps://printer.local:322/streaming/live/1");
        var description = new RtspResponse(200, new(StringComparer.OrdinalIgnoreCase) { ["Content-Base"] = address },
            "m=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\na=control:track1\r\n");
        if (!accepted)
        {
            Assert.Throws<InvalidDataException>(() => RtspTrack.Select(description, source));
            return;
        }

        var target = RtspTrack.Select(description, source).Target;
        Assert.Equal("rtsps://printer.local:322/streaming/live/1/track1", target.AbsoluteUri);
    }

    private static Task<BambuRtspSession> OpenAsync(RtspPrinter server, CancellationToken token, TimeProvider? clock = null) =>
        BambuRtspSession.OpenAsync("127.0.0.1", RtspPrinter.Serial, RtspPrinter.Code, server.Port, [server.Root], token, clock);

    private static void AssertRedacted(Exception error)
    {
        Assert.DoesNotContain(RtspPrinter.Code, error.ToString());
        Assert.DoesNotContain(RtspPrinter.Serial, error.ToString());
        Assert.DoesNotContain("127.0.0.1", error.ToString());
        Assert.DoesNotContain("test-nonce", error.ToString());
    }
}
