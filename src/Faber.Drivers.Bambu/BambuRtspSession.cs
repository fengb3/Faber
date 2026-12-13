using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Faber.Drivers.Bambu;

internal sealed class BambuRtspSession : IAsyncDisposable
{
    public const int DefaultPort = 322;
    private const int MaxEarlyBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly TimeProvider clock;
    private readonly RtcpReceiver receiver;
    private readonly TcpClient client = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly Queue<RtspPacket> early = new();
    private readonly byte[] prefix = new byte[4];
    private readonly Uri source;
    private SslStream stream = null!;
    private BufferedStream input = null!;
    private Task keepAlive = Task.CompletedTask;
    private RtspDigest? digest;
    private string? session;
    private int sequence;
    private readonly Lock probeGate = new();
    private int firstProbe;
    private int lastProbe;
    private bool consumerPaused;
    private long stateSince;
    private TimeSpan replyBudget;
    private TimeSpan probeInterval;
    private int disposed;
    private byte rtp;
    private byte rtcp;

    public byte[][] ParameterSets { get; private set; } = [];
    public int PayloadType { get; private set; }

    private BambuRtspSession(Uri source, TimeProvider clock)
    {
        this.source = source;
        this.clock = clock;
        receiver = new RtcpReceiver(clock);
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Do not expose camera addresses, challenge fields or TLS credentials in diagnostics.")]
    public static async Task<BambuRtspSession> OpenAsync(
        string host, string deviceId, string accessCode, int port, X509Certificate2Collection trustedRoots,
        CancellationToken cancellationToken, TimeProvider? clock = null, X509Certificate2Collection? intermediates = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (trustedRoots.Count == 0)
            throw new IOException("缺少拓竹打印机根证书。");
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new IOException("打印机相机地址无效。请检查登记信息。");

        clock ??= TimeProvider.System;
        var source = new UriBuilder("rtsps", host, port, "/streaming/live/1").Uri;
        var camera = new BambuRtspSession(source, clock);
        using var timeout = new CancellationTokenSource(Timeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await camera.ConnectAsync(host, deviceId, trustedRoots, intermediates, deadline.Token);
            await camera.HandshakeAsync(accessCode, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return camera;
        }
        catch (Exception ex)
        {
            await camera.DisposeAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                throw new TimeoutException("连接打印机相机超时。请检查网络和局域网实况设置。");
            throw ex switch
            {
                InvalidDataException => new IOException(ex.Message),
                AuthenticationException => new IOException("打印机相机 TLS 证书验证失败。请核对设备序列号、证书和系统时间。"),
                FormatException => new IOException("打印机相机返回了无效的媒体描述。"),
                _ => new IOException("无法连接打印机相机。请检查设备地址与局域网实况设置。"),
            };
        }
    }

    private async Task ConnectAsync(
        string host, string deviceId, X509Certificate2Collection trustedRoots,
        X509Certificate2Collection? intermediates, CancellationToken token)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.CustomTrustStore.AddRange(trustedRoots);
        if (intermediates is not null) policy.ExtraStore.AddRange(intermediates);
        await client.ConnectAsync(host, source.Port, token);
        stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = deviceId,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateChainPolicy = policy,
            RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                errors == SslPolicyErrors.None && certificate is X509Certificate2 leaf
                && leaf.MatchesHostname(deviceId, allowWildcards: false, allowCommonName: true),
        }, token);
        input = new BufferedStream(stream, 16 * 1024);
    }

    private async Task HandshakeAsync(string accessCode, CancellationToken token)
    {
        await RequestAsync("OPTIONS", source, "", accessCode, token);
        var description = await RequestAsync("DESCRIBE", source, "Accept: application/sdp\r\n", accessCode, token);
        var track = RtspTrack.Select(description, source);
        PayloadType = track.PayloadType;
        ParameterSets = track.ParameterSets;

        var setup = await RequestAsync("SETUP", track.Target, "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n", accessCode, token);
        var id = setup.SessionId;
        if (string.IsNullOrEmpty(id) || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '$' or '+')))
            throw new InvalidDataException("打印机相机会话标识无效。");
        session = id;
        (rtp, rtcp) = setup.GetChannels();
        probeInterval = setup.GetKeepAliveInterval();
        await RequestAsync("PLAY", source, "Range: npt=0.000-\r\n", accessCode, token);
        keepAlive = KeepAliveAsync(stopped.Token);
    }

    private async Task<RtspResponse> RequestAsync(
        string method, Uri target, string headers, string accessCode, CancellationToken token)
    {
        while (true)
        {
            await WriteAsync(method, target, headers, token);
            var response = await ReadResponseAsync(method == "PLAY", token);
            response.CheckSequence(sequence);
            if (response.Status == 401 && digest == null)
            {
                digest = new RtspDigest(response.Headers.GetValueOrDefault("WWW-Authenticate"), accessCode);
                early.Clear();
                continue;
            }
            response.CheckStatus(method, session);
            return response;
        }
    }

    private ValueTask WriteAsync(string method, Uri target, string headers, CancellationToken token)
    {
        var uri = target.AbsoluteUri;
        var sessionHeader = session == null ? "" : $"Session: {session}\r\n";
        var auth = digest?.Authorization(method, uri);
        var request = $"{method} {uri} RTSP/1.0\r\nCSeq: {++sequence}\r\n{sessionHeader}{auth}{headers}\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(request), token);
    }

    private async Task<RtspResponse> ReadResponseAsync(bool playing, CancellationToken token)
    {
        var total = 0;
        while (true)
        {
            var message = await RtspMessage.ReadAsync(input, prefix, clock, token);
            if (message is RtspResponse response)
                return response;
            if (!playing)
                throw new InvalidDataException("打印机相机在 PLAY 前发送了媒体数据。");

            var packet = (RtspPacket)message;
            total += packet.Data.Length;
            if (total > MaxEarlyBytes || early.Count >= 8192)
                throw new InvalidDataException("打印机相机在 PLAY 确认前发送的数据过多。");
            if (IsVideo(packet))
                early.Enqueue(packet);
        }
    }

    private bool IsVideo(RtspPacket packet)
    {
        if (packet.Channel == rtcp)
        {
            receiver.ObserveControl(packet.Data);
            return false;
        }
        if (packet.Channel != rtp)
            throw new InvalidDataException("打印机相机返回了未协商的交错通道。");
        receiver.ObserveVideo(packet.Data, PayloadType);
        return true;
    }

    // The caller reads packets serially. Only the keepalive loop writes after PLAY.
    [SuppressMessage("Usage", "MA0054", Justification = "Do not include transport details in user-visible camera errors.")]
    public async Task<RtspPacket> ReadRtpAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(Timeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token, stopped.Token);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (early.TryDequeue(out var buffered))
                return buffered;
            while (true)
            {
                var message = await RtspMessage.ReadAsync(input, prefix, clock, deadline.Token);
                if (message is RtspResponse response)
                    AcceptKeepAlive(response);
                else if (message is RtspPacket packet && IsVideo(packet))
                    return packet;
            }
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                throw new TimeoutException("等待打印机相机视频超时。请检查局域网连接。");
            if (ex is InvalidDataException)
                throw new IOException(ex.Message);
            throw new IOException("打印机相机连接已断开。请检查网络和局域网实况设置。");
        }
    }

    internal void SetConsumerPaused(bool paused)
    {
        lock (probeGate)
        {
            var now = clock.GetTimestamp();
            if (paused && !consumerPaused && firstProbe != 0)
                replyBudget -= clock.GetElapsedTime(stateSince, now);
            consumerPaused = paused;
            stateSince = now;
        }
    }

    private bool BeginKeepAlive()
    {
        lock (probeGate)
        {
            // Only GET_PARAMETER advances CSeq during PLAY. An arbitrary number of valid
            // replies can follow queued video, so record the contiguous range in constant space.
            var now = clock.GetTimestamp();
            var elapsed = clock.GetElapsedTime(stateSince, now);
            if (sequence == int.MaxValue || (consumerPaused && elapsed > Timeout))
                return false;
            if (firstProbe == 0)
            {
                firstProbe = sequence + 1;
                // A paused reader gets an extra interval to drain replies upon resuming.
                replyBudget = consumerPaused ? 2 * probeInterval : probeInterval;
                if (!consumerPaused)
                    stateSince = now;
            }
            else if (replyBudget <= (consumerPaused ? TimeSpan.Zero : elapsed))
                return false;
            lastProbe = sequence + 1;
            return true;
        }
    }

    private void AcceptKeepAlive(RtspResponse response)
    {
        lock (probeGate)
        {
            if (firstProbe == 0)
                throw new InvalidDataException("打印机相机返回了意外的保活响应。");
            response.CheckSequence(firstProbe);
            response.CheckStatus("GET_PARAMETER", session);
            firstProbe = firstProbe == lastProbe ? 0 : firstProbe + 1;
            replyBudget = probeInterval;
            stateSince = clock.GetTimestamp();
        }
    }

    private static Task<bool> NextTickAsync(PeriodicTimer timer, CancellationToken token) =>
        timer.WaitForNextTickAsync(token).AsTask();

    private async Task KeepAliveAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(probeInterval, clock);
        // Some printers stop sending RTP without RTCP feedback even with a live RTSP session.
        using var feedback = new PeriodicTimer(TimeSpan.FromSeconds(2), clock);
        try
        {
            var ping = NextTickAsync(timer, token);
            var report = NextTickAsync(feedback, token);
            while (true)
            {
                var tick = await Task.WhenAny(ping, report);
                if (!await tick)
                    return;
                if (tick == report)
                {
                    if (receiver.CreateReport(rtcp) is { } message)
                        await stream.WriteAsync(message, token);
                    report = NextTickAsync(feedback, token);
                    continue;
                }
                if (!BeginKeepAlive())
                    break;
                await WriteAsync("GET_PARAMETER", source, "Content-Length: 0\r\n", token);
                ping = NextTickAsync(timer, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            // Signal the same connection failure to the reader as for a missed response.
        }
        await stopped.CancelAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            await stopped.CancelAsync();
            await keepAlive;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            if (session != null)
                await WriteAsync("TEARDOWN", source, "", limit.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The device may have closed the connection already.
        }
        finally
        {
            await CloseTransportAsync();
        }
    }

    private async Task CloseTransportAsync()
    {
        try
        {
            // TEARDOWN ends the RTSP session. Also notify the TLS peer even after a cancelled read.
            if (stream is { IsAuthenticated: true })
                await stream.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            // A disconnected or unresponsive peer may not finish TLS shutdown.
        }
        finally
        {
            client.Dispose();
            if (input != null)
                await input.DisposeAsync();
            else if (stream != null)
                await stream.DisposeAsync();
            stopped.Dispose();
        }
    }
}
