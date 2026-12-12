using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Faber.Drivers.Bambu;

internal sealed class CameraMedia(Func<ProcessStartInfo, Process> start, TimeSpan? decodeTimeout = null)
{
    private const int MaxJpeg = 8 * 1024 * 1024;
    private const string DecoderArguments = "-nostdin -hide_banner -loglevel error -xerror -err_detect explode -f h264 -i pipe:0 -frames:v 1 -c:v mjpeg -f image2pipe pipe:1";
    private const string PlayerArguments = "-hide_banner -loglevel error -autoexit -f h264 -i pipe:0";
    private static readonly string[] MediaEnvironment =
    [
        "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE",
        "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "LANG",
    ];

    internal static CameraMedia ForSnapshot(string? path = null) => Resolve("ffmpeg", path);
    internal static CameraMedia ForLive(string? path = null) => Resolve("ffplay", path);

    private static CameraMedia Resolve(string tool, string? path)
    {
        var file = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        path ??= Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            var executable = Path.Combine(directory, file);
            if (!File.Exists(executable) || !CanExecute(executable))
                continue;

            return new CameraMedia(info =>
            {
                info.FileName = executable;
                return Process.Start(info) ?? throw StartFailure(tool);
            });
        }
        throw new IOException($"未找到 {tool}。请安装包含 {tool} 的 FFmpeg，并将其所在的绝对目录加入 PATH。");
    }

    private static bool CanExecute(string path)
    {
        if (OperatingSystem.IsWindows())
            return true;
        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & execute) != UnixFileMode.None;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static IOException StartFailure(string tool) => new($"无法启动 {tool}。请检查本机安装和执行权限。");

    [SuppressMessage("Usage", "MA0054", Justification = "Do not surface local paths or child process details.")]
    private Process Start(string tool, string arguments)
    {
        var info = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments.Split(' '))
            info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var variable in MediaEnvironment)
        {
            if (Environment.GetEnvironmentVariable(variable) is { } value)
                info.Environment[variable] = value;
        }

        try
        {
            return start(info);
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
        {
            throw StartFailure(tool);
        }
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Preserve the caller's token and hide pipe errors from diagnostics.")]
    internal async Task<byte[]> DecodeAsync(VideoFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!frame.IsKeyFrame)
            throw new IOException("缺少可解码的相机关键帧。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(decodeTimeout ?? TimeSpan.FromSeconds(10));
        using var decoder = Start("ffmpeg", DecoderArguments);
        var exit = decoder.WaitForExitAsync(CancellationToken.None);
        var errors = DrainAsync(decoder.StandardError);
        var output = ReadJpegAsync(decoder.StandardOutput.BaseStream);
        var input = SendFirstAsync(decoder, frame, snapshot: true, deadline.Token);
        var completed = Task.WhenAll(input, output, errors, exit);
        try
        {
            // Report oversized output immediately, even if the decoder never exits.
            var jpeg = await output.WaitAsync(deadline.Token);
            await completed.WaitAsync(deadline.Token);
            if (decoder.ExitCode != 0)
                throw new IOException("ffmpeg 解码失败。请检查设备的视频流和本机解码支持。");
            return jpeg;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("ffmpeg 截图解码超时。请检查本机解码器。");
        }
        finally
        {
            await ReapAsync(decoder, completed);
        }
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Report which media tool failed without exposing pipe details.")]
    private static async Task SendFirstAsync(Process process, VideoFrame frame, bool snapshot, CancellationToken token)
    {
        try
        {
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(frame.Data, token);
            if (snapshot)
                input.Close();
        }
        catch (IOException)
        {
            throw new IOException(snapshot ? "无法向 ffmpeg 写入截图数据。" : "ffplay 未能接收首帧。请检查播放器和显示环境。");
        }
    }

    private static async Task<byte[]> ReadJpegAsync(Stream output)
    {
        using var jpeg = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await output.ReadAsync(buffer, CancellationToken.None)) != 0)
        {
            if (jpeg.Length + read > MaxJpeg)
                throw new IOException("ffmpeg 输出的截图超过 8 MiB。");
            await jpeg.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None);
        }
        var bytes = jpeg.ToArray();
        ReadOnlySpan<byte> nextImage = [0xff, 0xd9, 0xff, 0xd8];
        if (bytes is not [0xff, 0xd8, 0xff, .., 0xff, 0xd9] || bytes.AsSpan().IndexOf(nextImage) >= 0)
            throw new IOException("ffmpeg 未返回完整的 JPEG 截图。请检查相机视频流。");
        return bytes;
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Distinguish user cancellation from a stalled player.")]
    internal async Task PlayAsync(IAsyncEnumerable<VideoFrame> frames, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await using var stream = frames.GetAsyncEnumerator(lifetime.Token);
            if (!await stream.MoveNextAsync())
                throw StreamLost();
            await PlayUntilClosedAsync(stream, lifetime);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Translate the player pipe deadline to a user-visible timeout.")]
    private async Task PlayUntilClosedAsync(IAsyncEnumerator<VideoFrame> stream, CancellationTokenSource lifetime)
    {
        using var player = Start("ffplay", PlayerArguments);
        var exit = player.WaitForExitAsync(CancellationToken.None);
        var errors = ReadPlayerErrorsAsync(player.StandardError.BaseStream);
        var output = DrainAsync(player.StandardOutput);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        var input = SendFirstAsync(player, stream.Current, snapshot: false, lifetime.Token);
        try
        {
            await input.WaitAsync(lifetime.Token);
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            input = FeedAsync(stream, player.StandardInput.BaseStream, lifetime);
            var first = await Task.WhenAny(exit, input).WaitAsync(lifetime.Token);
            await first;
            // A clean window close can break the input pipe before process exit is signalled.
            lifetime.CancelAfter(TimeSpan.FromSeconds(2));
            await exit.WaitAsync(lifetime.Token);
            if (player.ExitCode != 0 || await errors.WaitAsync(lifetime.Token))
                throw new IOException("ffplay 播放失败。请检查显示环境和本机解码支持。");
        }
        catch (Exception) when (lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("ffplay 长时间没有响应，已停止播放。");
        }
        finally
        {
            await lifetime.CancelAsync();
            await ReapAsync(player, Task.WhenAll(input, output, errors, exit));
        }
    }

    private static IOException StreamLost() => new("相机视频流已中断。请检查设备和网络连接。");

    private static async Task FeedAsync(IAsyncEnumerator<VideoFrame> stream, Stream input, CancellationTokenSource lifetime)
    {
        while (await stream.MoveNextAsync())
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await input.WriteAsync(stream.Current.Data, lifetime.Token);
            }
            catch (IOException)
            {
                return;
            }
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        throw StreamLost();
    }

    // ffplay can handle a fatal input error and a window close through the same exit(0)
    // path. Keep a bounded overlap across reads and never forward child diagnostics.
    private static async Task<bool> ReadPlayerErrorsAsync(Stream stream)
    {
        const int overlap = 64;
        var buffer = new byte[8192 + overlap];
        var retained = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(retained), CancellationToken.None)) != 0)
        {
            var text = buffer.AsSpan(0, retained + read);
            if (text.IndexOf("Failed to open file 'pipe:0'"u8) >= 0
                || text.IndexOf("Could not play 'pipe:0'"u8) >= 0
                || text.IndexOf("pipe:0: Invalid data found"u8) >= 0
                || text.IndexOf("pipe:0: could not find codec parameters"u8) >= 0
                || text.IndexOf("Failed to configure output pad"u8) >= 0)
            {
                await stream.CopyToAsync(Stream.Null, CancellationToken.None);
                return true;
            }
            retained = Math.Min(text.Length, overlap);
            text[^retained..].CopyTo(buffer);
        }
        return false;
    }

    private static Task DrainAsync(StreamReader reader) => reader.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);

    private static async Task ReapAsync(Process process, Task completed)
    {
        // Process.Dispose leaves streams acquired through Standard* to the caller.
        await using var input = process.StandardInput.BaseStream;
        using var output = process.StandardOutput;
        using var errors = process.StandardError;
        // Anonymous pipe writes can remain blocked until their reader exits.
        if (!process.HasExited)
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The window closed between HasExited and Kill.
            }
        }
        await completed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
