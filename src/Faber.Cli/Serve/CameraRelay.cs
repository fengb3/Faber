using System.Threading.Channels;
using Faber.Registry;

namespace Faber.Serve;

internal sealed record MediaFrame(byte[] Bytes, string ObservedAt, bool Key);

internal sealed class CameraViewer
{
    // Never wait for a socket on the capture path. Dropping arbitrary H.264 deltas
    // would corrupt subsequent frames, so disconnect an overflowing consumer.
    internal Channel<MediaFrame?> Frames { get; } = Channel.CreateBounded<MediaFrame?>(8);
    private bool ready;
    internal bool Offer(MediaFrame? frame)
    {
        if (!ready && frame is not { Key: true }) return true;
        ready = frame is not null;
        if (Frames.Writer.TryWrite(frame)) return true;
        Frames.Writer.TryComplete(new IOException("相机接收过慢，请重新连接。"));
        return false;
    }
}

internal sealed class CameraRelay(PrinterRegistry registry, PrinterSession session, CancellationToken stopping)
{
    private readonly Lock gate = new();
    private readonly Dictionary<(Guid Id, string Lens), Source> sources = [];

    private sealed class Source(RegisteredPrinter printer, string lens, CancellationToken token) : IDisposable
    {
        internal RegisteredPrinter Printer { get; } = printer;
        internal string Lens { get; } = lens;
        internal HashSet<CameraViewer> Viewers { get; } = [];
        internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal Task Worker { get; set; } = Task.CompletedTask;
        internal Task Cancellation { get; set; } = Task.CompletedTask;
        internal bool Closing { get; set; }
        internal bool Started { get; set; }

        public void Dispose() => Stop.Dispose();
    }

    internal bool Current(RegisteredPrinter printer) => registry.List().Any(printer.MatchesObservation);

    internal async Task<MediaFrame> SnapshotAsync(RegisteredPrinter printer, string lens, CancellationToken token)
    {
        // A switch from live can arrive before its final viewer has finished releasing the driver.
        // Keep the independent snapshot operation and never reuse a cached live frame.
        Task? closing;
        lock (gate)
        {
            closing = sources.TryGetValue((printer.Id, lens), out var source) && source.Closing
                ? source.Worker : null;
        }
        if (closing is not null) await closing.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var frame = await session.RunServiceAsync(printer, async (target, ct) =>
        {
            var camera = target.CameraStream ?? throw new IOException("驱动不支持截图。");
            return await camera.SnapshotAsync(lens, ct);
        }, token);
        var bytes = CameraFrameValidation.Decode(frame, lens, first: true);
        if (!Current(printer)) throw new IOException("打印机连接已更改。");
        return new(bytes, frame.ObservedAt, true);
    }

    internal async Task<bool> WatchAsync(RegisteredPrinter printer, string lens,
        Func<ChannelReader<MediaFrame?>, Task> write, CancellationToken token)
    {
        var viewer = new CameraViewer();
        var source = await JoinAsync(printer, lens, viewer, token);
        if (source is null) return false;
        try
        {
            await write(viewer.Frames.Reader);
            return true;
        }
        finally
        {
            bool last;
            lock (gate)
            {
                source.Viewers.Remove(viewer);
                last = source.Viewers.Count == 0 && !source.Closing;
                if (last)
                {
                    source.Closing = true;
                    source.Cancellation = source.Stop.CancelAsync();
                }
            }
            if (last)
            {
                await source.Worker;
            }
        }
    }

    private async Task<Source?> JoinAsync(RegisteredPrinter printer, string lens, CameraViewer viewer, CancellationToken token)
    {
        Source source;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (!sources.TryGetValue((printer.Id, lens), out source!))
                {
                    if (sources.Count >= 8) return null;
                    source = new Source(printer, lens, stopping);
                    sources.Add((printer.Id, lens), source);
                    source.Worker = Task.Run(() => CaptureAsync(source), CancellationToken.None);
                }
                if (!source.Closing)
                {
                    if (!source.Printer.MatchesObservation(printer)) throw new IOException("打印机连接已更改。");
                    if (source.Viewers.Count >= 8) return null;
                    source.Viewers.Add(viewer);
                    return source;
                }
            }
            await source.Worker.WaitAsync(token);
        }
    }

    private async Task CaptureAsync(Source source)
    {
        var token = source.Stop.Token;
        try
        {
            while (!token.IsCancellationRequested && Current(source.Printer))
            {
                try
                {
                    await session.RunServiceAsync(source.Printer, (target, ct) => PumpAsync(target, source, ct), token);
                    return;
                }
                catch (Exception) when (source.Started && !token.IsCancellationRequested)
                {
                    if (!Current(source.Printer)) return;
                    if (!Broadcast(source, null)) return;
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
            }
        }
        catch (Exception)
        {
            // The HTTP layer maps a closed source to a generic media error.
        }
        finally
        {
            lock (gate)
            {
                source.Closing = true;
                sources.Remove((source.Printer.Id, source.Lens));
                foreach (var viewer in source.Viewers) viewer.Frames.Writer.TryComplete();
            }
            await source.Cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            source.Dispose();
        }
    }

    private async Task<bool> PumpAsync(BoundPrinter target, Source source, CancellationToken token)
    {
        var camera = target.CameraStream ?? throw new IOException("驱动不支持实况。");
        var parameters = new CameraParameters();
        while (!token.IsCancellationRequested)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            var frame = await camera.NextAsync(source.Lens, limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            var bytes = parameters.Decode(frame, source.Lens);
            if (!Current(source.Printer)) return false;
            source.Started = true;
            if (!Broadcast(source, new(bytes, frame.ObservedAt, frame.IsKeyFrame))) return false;
        }
        return false;
    }

    private bool Broadcast(Source source, MediaFrame? frame)
    {
        lock (gate)
        {
            source.Viewers.RemoveWhere(viewer => !viewer.Offer(frame));
            if (source.Viewers.Count == 0) source.Closing = true;
            return !source.Closing;
        }
    }
}
