using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuCameraDriver(ICurrentPrinter current, int mqttPort, int mediaPort,
    X509Certificate2Collection roots, Func<bool, CameraMedia> resolve, TimeProvider? clock = null) : IPrinterCameraDriver
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(20);

    internal BambuCameraDriver(ICurrentPrinter current) : this(current, 8883, BambuRtspSession.DefaultPort,
        BambuLanReader.TrustedRoots, live => live ? CameraMedia.ForLive() : CameraMedia.ForSnapshot())
    {
    }

    public Task<CameraSnapshot> SnapshotAsync(string? cameraId, CancellationToken token) =>
        RunAsync(cameraId, false, async (id, frames, ct) =>
        {
            var media = resolve(false);
            await using var stream = frames.GetAsyncEnumerator(ct);
            if (!await stream.MoveNextAsync())
                throw new IOException("未收到相机关键帧。");
            var frame = stream.Current;
            var jpeg = await media.DecodeAsync(frame, ct);
            return new CameraSnapshot(id, frame.ReceivedAt.ToString("O", CultureInfo.InvariantCulture),
                Convert.ToBase64String(jpeg));
        }, token);

    public Task LiveAsync(string? cameraId, CancellationToken token) =>
        RunAsync(cameraId, true, async (_, frames, ct) =>
        {
            await resolve(true).PlayAsync(frames, ct);
            return 0;
        }, token);

    private async Task<T> RunAsync<T>(string? cameraId, bool live,
        Func<string, IAsyncEnumerable<VideoFrame>, CancellationToken, Task<T>> action, CancellationToken token)
    {
        var (host, deviceId, accessCode) = BambuLanDriver.Bind(current, token);
        var name = current.GetTarget(BambuLanDriver.DriverKey).Name;
        var intermediates = new X509Certificate2Collection();
        try
        {
            var options = BambuLanReader.CreateOptions(host, deviceId, accessCode, mqttPort, roots, intermediates);
            var session = new BambuCameraSession(deviceId, name, live);
            return await session.RunAsync(options, cameraId,
                (id, ct) => action(id, FramesAsync(host, deviceId, accessCode, intermediates, ct), ct), token);
        }
        finally
        {
            foreach (var certificate in intermediates) certificate.Dispose();
        }
    }

    private async IAsyncEnumerable<VideoFrame> FramesAsync(string host, string deviceId, string accessCode,
        X509Certificate2Collection intermediates, [EnumeratorCancellation] CancellationToken token)
    {
        // Share the first budget across the handshake and all packets up to a usable key frame.
        using var timeout = new CancellationTokenSource(FrameTimeout, clock ?? TimeProvider.System);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        await using var session = await WithinDeadlineAsync(
            ct => BambuRtspSession.OpenAsync(host, deviceId, accessCode, mediaPort, roots, ct, clock, intermediates), deadline.Token, token);
        var frames = new H264Frames(session.PayloadType, session.ParameterSets);
        while (!token.IsCancellationRequested)
        {
            var packet = await WithinDeadlineAsync(session.ReadRtpAsync, deadline.Token, token);
            if (frames.Push(packet.Data, packet.ReceivedAt) is not { } frame)
                continue;
            timeout.CancelAfter(FrameTimeout);
            token.ThrowIfCancellationRequested();
            yield return frame;
        }
        token.ThrowIfCancellationRequested();
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Report a stalled video stream separately from user cancellation.")]
    private static async Task<T> WithinDeadlineAsync<T>(Func<CancellationToken, Task<T>> read,
        CancellationToken deadline, CancellationToken token)
    {
        try
        {
            deadline.ThrowIfCancellationRequested();
            return await read(deadline);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("等待完整相机画面超时。请检查局域网连接和视频编码。");
        }
    }
}
