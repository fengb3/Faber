using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuCameraDriver(ICurrentPrinter current, int mqttPort, int mediaPort,
    X509Certificate2Collection roots, Func<bool, CameraMedia> resolve, TimeProvider? clock = null)
    : IPrinterCameraDriver, IPrinterCameraStreamDriver, IAsyncDisposable
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(20);

    private readonly Lock gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<TaskCompletionSource<CameraStreamFrame>> requests =
        Channel.CreateBounded<TaskCompletionSource<CameraStreamFrame>>(1);
    private Task? capture;
    private Task<CameraStreamFrame>? pending;
    private string? selected;
    private bool streaming;
    private bool disposed;

    internal BambuCameraDriver(ICurrentPrinter current) : this(current, 8883, BambuRtspSession.DefaultPort,
        BambuLanReader.TrustedRoots, live => live ? CameraMedia.ForLive() : CameraMedia.ForSnapshot())
    {
    }

    public Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token) =>
        ReadAsync(cameraId, false, token);

    public Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token) =>
        ReadAsync(cameraId, true, token);

    private Task<CameraStreamFrame> ReadAsync(string? cameraId, bool live, CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (pending is { IsCompleted: false })
                throw new InvalidOperationException("请等待上一次相机读取完成。");
            if (capture is not null && (!live || !streaming))
                throw new InvalidOperationException("同一相机会话只能执行一次截图或连续读取实况。");
            if (selected is not null && cameraId is not null && cameraId != selected)
                throw new InvalidOperationException("实况期间不能更换镜头，请重新开始取流。");

            pending = RequestAsync(cameraId, live, token);
            return pending;
        }
    }

    private async Task<CameraStreamFrame> RequestAsync(string? cameraId, bool live, CancellationToken token)
    {
        // The plugin supplies a new token for each call. Only cancellation while reading ends the session.
        await using var registration = token.Register(stop.Cancel);
        token.ThrowIfCancellationRequested();
        if (capture is null)
        {
            streaming = live;
            capture = RunAsync(cameraId, live, ServeAsync, stop.Token);
        }

        var response = new TaskCompletionSource<CameraStreamFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!capture.IsCompleted)
            await requests.Writer.WriteAsync(response, token);
        try
        {
            // The capture task retains any terminal source error, including one received between calls.
            if (!live || await Task.WhenAny(response.Task, capture) == capture)
                await capture;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }

        token.ThrowIfCancellationRequested();
        var frame = await response.Task;
        selected = frame.CameraId;
        return frame;
    }

    private async Task<bool> ServeAsync(BambuCameraSession source, string id,
        IAsyncEnumerable<VideoFrame> frames, CancellationToken token)
    {
        await using var stream = frames.GetAsyncEnumerator(token);
        do
        {
            // Keep MQTT active but do not read ahead while the consumer is writing a frame.
            var response = await requests.Reader.ReadAsync(token);
            if (!await stream.MoveNextAsync())
                throw new IOException("未收到完整相机画面。");
            var frame = stream.Current;
            var result = new CameraStreamFrame(id, frame.ReceivedAt.ToString("O", CultureInfo.InvariantCulture),
                "h264-annex-b", frame.IsKeyFrame, Convert.ToBase64String(frame.Data));
            source.Deliver(response, result, token);
        }
        while (streaming);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
        }

        await stop.CancelAsync();
        // RequestAsync propagates session failures to the caller. Teardown only waits for cleanup.
        if (capture is not null)
            await capture.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (pending is not null)
            await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stop.Dispose();
    }

    Task<CameraSnapshot> IPrinterCameraDriver.SnapshotAsync(string? cameraId, CancellationToken token) =>
        RunAsync(cameraId, false, async (_, id, frames, ct) =>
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
        RunAsync(cameraId, true, async (_, _, frames, ct) =>
        {
            await resolve(true).PlayAsync(frames, ct);
            return 0;
        }, token);

    private async Task<T> RunAsync<T>(string? cameraId, bool live,
        Func<BambuCameraSession, string, IAsyncEnumerable<VideoFrame>, CancellationToken, Task<T>> action, CancellationToken token)
    {
        var (host, deviceId, accessCode) = BambuLanDriver.Bind(current, token);
        var name = current.GetTarget(BambuLanDriver.DriverKey).Name;
        var intermediates = new X509Certificate2Collection();
        try
        {
            var options = BambuLanReader.CreateOptions(host, deviceId, accessCode, mqttPort, roots, intermediates);
            var source = new BambuCameraSession(deviceId, name, live);
            return await source.RunAsync(options, cameraId,
                (id, ct) => action(source, id, FramesAsync(host, deviceId, accessCode, intermediates, ct), ct), token);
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
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            token.ThrowIfCancellationRequested();
            session.SetConsumerPaused(true);
            yield return frame;
            session.SetConsumerPaused(false);
            timeout.CancelAfter(FrameTimeout);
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
