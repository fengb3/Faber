using System.Diagnostics;
using System.Runtime.CompilerServices;
using Faber.Drivers.Bambu;

namespace Faber.Tests;

[Collection("Access code environment")]
public sealed class CameraMediaTests
{
    private static readonly VideoFrame KeyFrame = new([0, 0, 0, 1, 0x65, 4], true, DateTimeOffset.UnixEpoch);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(8);

    [Fact]
    public void ResolvesOnlyInstalledToolsFromAbsolutePathEntries()
    {
        var directory = Directory.CreateTempSubdirectory("faber-test-path-");
        try
        {
            var executable = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            var path = Path.Combine(directory.FullName, executable);
            File.WriteAllText(path, "");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserExecute);

            var relative = Path.GetRelativePath(Environment.CurrentDirectory, directory.FullName);
            if (!Path.IsPathFullyQualified(relative))
                Assert.Throws<IOException>(() => CameraMedia.ForSnapshot(relative));

            Assert.Contains("ffmpeg", Assert.Throws<IOException>(() => CameraMedia.ForSnapshot("")).Message);
            Assert.Contains("ffplay", Assert.Throws<IOException>(() => CameraMedia.ForLive(directory.FullName)).Message);
            Assert.NotNull(CameraMedia.ForSnapshot(directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DecodesOnlyTheSuppliedKeyFrameAndDrainsStderrBeforeEof()
    {
        const string codeVariable = "FABER_BAMBU_ACCESS_CODE";
        var originalCode = Environment.GetEnvironmentVariable(codeVariable);
        var originalReport = Environment.GetEnvironmentVariable("FFREPORT");
        var media = new CameraMedia(info =>
        {
            CheckPipes(info, "-nostdin -hide_banner -loglevel error -xerror -err_detect explode -f h264 -i pipe:0 -frames:v 1 -c:v mjpeg -f image2pipe pipe:1");
            return RunPython(info, """
                sys.stderr.buffer.write(b'x' * 512000)
                assert sys.stdin.buffer.read() == bytes([0,0,0,1,101,4])
                sys.stdout.buffer.write(bytes([255,216,255,219,1,2,255,217]))
                """);
        });
        try
        {
            Environment.SetEnvironmentVariable(codeVariable, "fake-code-123");
            Environment.SetEnvironmentVariable("FFREPORT", "file=fake.log");
            var photo = await media.DecodeAsync(KeyFrame, CancellationToken.None).WaitAsync(TestTimeout);
            Assert.Equal<byte>([255, 216, 255, 219, 1, 2, 255, 217], photo);
        }
        finally
        {
            Environment.SetEnvironmentVariable(codeVariable, originalCode);
            Environment.SetEnvironmentVariable("FFREPORT", originalReport);
        }
    }

    [Theory]
    [InlineData("sys.stdout.buffer.write(b'invalid')")]
    [InlineData("sys.stdout.buffer.write(bytes([255,216,255,219,255,217]) * 2)")]
    [InlineData("sys.stdout.buffer.write(bytes([255,216,255,219]))")]
    [InlineData("sys.stdout.buffer.write(bytes([255,216,255,219,255,217])); sys.exit(2)")]
    [InlineData("sys.stdout.buffer.write(bytes([255,216,255]) + bytes(8*1024*1024) + bytes([255,217])); time.sleep(30)")]
    public async Task RejectsInvalidOrOversizedDecoderOutputAndHidesLogs(string script)
    {
        var media = new CameraMedia(info => RunPython(info, $"sys.stdin.buffer.read(); print('fake-code-123',file=sys.stderr); {script}"));
        var error = await Assert.ThrowsAsync<IOException>(() => media.DecodeAsync(KeyFrame, CancellationToken.None).WaitAsync(TestTimeout));
        Assert.DoesNotContain("fake-code-123", error.ToString());
    }

    [Fact]
    public async Task RejectsNonKeyFrameBeforeStartingDecoder()
    {
        var media = new CameraMedia(_ => throw new InvalidOperationException());
        await Assert.ThrowsAsync<IOException>(() => media.DecodeAsync(KeyFrame with { IsKeyFrame = false }, CancellationToken.None));
    }

    [Fact]
    public async Task TimesOutAndReapsUnresponsiveDecoderWhileInputIsBlocked()
    {
        using var simulator = new HangingTool();
        var media = new CameraMedia(simulator.Start, TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            media.DecodeAsync(KeyFrame with { Data = new byte[1024 * 1024] }, CancellationToken.None).WaitAsync(TestTimeout));
        Assert.True(simulator.HasExited);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingBlockedInputReapsProcessAndPreservesToken(bool live)
    {
        using var simulator = new HangingTool();
        var media = new CameraMedia(simulator.Start);
        using var source = new CancellationTokenSource();
        var frame = KeyFrame with { Data = new byte[1024 * 1024] };
        var operation = live
            ? media.PlayAsync(Streaming(frame), source.Token)
            : media.DecodeAsync(frame, source.Token);
        await source.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TestTimeout));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.True(simulator.HasExited);
    }

    [Fact]
    public async Task CancellationBeforeFirstFramePreservesCallerTokenAndDoesNotLaunch()
    {
        using var source = new CancellationTokenSource();
        var media = new CameraMedia(_ => throw new InvalidOperationException());
        var operation = media.PlayAsync(Waiting(), source.Token);
        await source.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TestTimeout));
        Assert.Equal(source.Token, error.CancellationToken);

        static async IAsyncEnumerable<VideoFrame> Waiting([EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            yield return KeyFrame;
        }
    }

    [Fact]
    public async Task PlayerMustAcceptFirstFrameBeforeCleanWindowClose()
    {
        var media = new CameraMedia(info => RunPython(info, "sys.exit(0)"));
        var frame = KeyFrame with { Data = new byte[1024 * 1024] };
        var error = await Assert.ThrowsAsync<IOException>(() =>
            media.PlayAsync(Streaming(frame), CancellationToken.None).WaitAsync(TestTimeout));
        Assert.Contains("ffplay", error.Message);
    }

    [Fact]
    public async Task ClosingPlayerStopsPendingNetworkReadAndDrainsBothPipes()
    {
        var stopped = false;
        var media = new CameraMedia(info =>
        {
            CheckPipes(info, "-hide_banner -loglevel error -autoexit -f h264 -i pipe:0");
            return RunPython(info, """
                sys.stderr.buffer.write(b'x' * 512000)
                sys.stdout.buffer.write(b'x' * 512000)
                assert sys.stdin.buffer.read(6) == bytes([0,0,0,1,101,4])
                """);
        });
        await media.PlayAsync(Streaming(KeyFrame, () => stopped = true), CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(stopped);
    }

    [Theory]
    [InlineData("Failed to open file 'pipe:0' or configure filtergraph")]
    [InlineData("pipe:0: could not find codec parameters")]
    [InlineData("pipe:0: Invalid data found when processing input")]
    public async Task FailsWhenPlayerReportsStartupFailureButExitsWithZero(string diagnostic)
    {
        var media = new CameraMedia(info => RunPython(info, $"""
            sys.stdin.buffer.read(6)
            sys.stderr.buffer.write(b'x' * 512000 + b"\n{diagnostic}\nfake-code-123\n")
            """));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            media.PlayAsync(Streaming(KeyFrame), CancellationToken.None).WaitAsync(TestTimeout));
        Assert.Contains("ffplay", error.Message);
        Assert.DoesNotContain("fake-code-123", error.ToString());
        Assert.DoesNotContain("pipe:0", error.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosesAllRedirectedPipesAfterToolExit(bool live)
    {
        Stream[] pipes = [];
        var media = new CameraMedia(info =>
        {
            var process = RunPython(info, live ? "sys.stdin.buffer.read(6)"
                : "sys.stdin.buffer.read(); sys.stdout.buffer.write(bytes.fromhex('ffd8ffe00001ffd9'))");
            pipes = [process.StandardInput.BaseStream, process.StandardOutput.BaseStream, process.StandardError.BaseStream];
            return process;
        });
        if (live)
            await media.PlayAsync(Streaming(KeyFrame), CancellationToken.None).WaitAsync(TestTimeout);
        else
            await media.DecodeAsync(KeyFrame, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(3, pipes.Length);
        Assert.All(pipes, pipe => Assert.False(pipe.CanRead || pipe.CanWrite));
    }

    [Fact]
    public async Task PlayerFailureEndsPendingReadAndHidesChildDiagnostics()
    {
        var stopped = false;
        var media = new CameraMedia(info => RunPython(info, "sys.stdin.buffer.read(6); sys.exit('fake-code-123')"));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            media.PlayAsync(Streaming(KeyFrame, () => stopped = true), CancellationToken.None).WaitAsync(TestTimeout));
        Assert.DoesNotContain("fake-code-123", error.ToString());
        Assert.True(stopped);
    }

    [Fact]
    public async Task LostVideoStreamReapsUnresponsivePlayer()
    {
        using var simulator = new HangingTool();
        var media = new CameraMedia(simulator.Start);
        await Assert.ThrowsAsync<IOException>(() => media.PlayAsync(Disconnected(), CancellationToken.None).WaitAsync(TestTimeout));
        Assert.True(simulator.HasExited);
    }

    private static async IAsyncEnumerable<VideoFrame> Streaming(
        VideoFrame frame, Action? stopped = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        try
        {
            yield return frame;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        finally
        {
            stopped?.Invoke();
        }
    }

    private static async IAsyncEnumerable<VideoFrame> Disconnected()
    {
        yield return KeyFrame;
        await Task.Yield();
    }

    private static void CheckPipes(ProcessStartInfo info, string arguments)
    {
        Assert.False(info.UseShellExecute);
        Assert.True(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
        Assert.Equal(arguments, string.Join(' ', info.ArgumentList));
        Assert.Empty(info.Arguments);
        Assert.DoesNotContain("FABER_BAMBU_ACCESS_CODE", info.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("FABER_MOONRAKER_API_KEY", info.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("FFREPORT", info.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("fake-code-123", info.Environment.Values, StringComparer.Ordinal);
    }

    private static Process RunPython(ProcessStartInfo info, string script)
    {
        info.FileName = OperatingSystem.IsWindows() ? "python" : "python3";
        info.ArgumentList.Clear();
        info.ArgumentList.Add("-I");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("import sys,time\n" + script);
        return Process.Start(info)!;
    }

    private sealed class HangingTool : IDisposable
    {
        private Process? monitor;

        public bool HasExited => monitor is { HasExited: true };

        public Process Start(ProcessStartInfo info)
        {
            var child = RunPython(info, "time.sleep(30)");
            monitor = Process.GetProcessById(child.Id);
            return child;
        }

        public void Dispose()
        {
            if (monitor is { HasExited: false })
                monitor.Kill();
            monitor?.Dispose();
        }
    }
}
