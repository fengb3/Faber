using System.IO.Pipes;

namespace Faber.Tests;

public sealed class CameraOutputTests
{
    private static readonly byte[] Frame = [0, 0, 1, 0x65, 0xff, 0, 0x80];

    [Fact]
    public void RejectsTerminalBeforeConnecting()
    {
        var error = Assert.Throws<InvalidOperationException>(() => CameraOutput.Open(redirected: false, stdout: 0));
        Assert.Contains("管道", error.Message);
        Assert.Contains("重定向", error.Message);
    }

    [Fact]
    public async Task WritesAndFlushesExactBytesForEachFrame()
    {
        using var stream = new RecordingStream();
        using var output = new CameraOutput(stream);
        Assert.True(await output.WriteAsync(Frame, allowClosedPipe: false, CancellationToken.None));
        Assert.Equal(Frame, stream.ToArray());
        Assert.Equal(1, stream.Flushes);
        Assert.True(await output.WriteAsync(Frame, allowClosedPipe: true, CancellationToken.None));
        Assert.Equal([.. Frame, .. Frame], stream.ToArray());
        Assert.Equal(2, stream.Flushes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopsOnlyOnLiveReaderCloseAfterFirstFrame(bool wroteFirstFrame)
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using var output = BorrowPipe(pipe);
        if (wroteFirstFrame)
            Assert.True(await output.WriteAsync(Frame, allowClosedPipe: false, CancellationToken.None));

        pipe.DisposeLocalCopyOfClientHandle();
        if (wroteFirstFrame)
            Assert.False(await output.WriteAsync(Frame, allowClosedPipe: true, CancellationToken.None));
        else
            await Assert.ThrowsAsync<IOException>(() => output.WriteAsync(Frame, allowClosedPipe: false, CancellationToken.None));
    }

    [Fact]
    public async Task LeavesBorrowedHandleOpen()
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using (var output = BorrowPipe(pipe))
            Assert.True(await output.WriteAsync(Frame, allowClosedPipe: false, CancellationToken.None));
        await pipe.WriteAsync(Frame);
    }

    private static CameraOutput BorrowPipe(AnonymousPipeServerStream pipe)
    {
#pragma warning disable S3869 // Each test owns the pipe until after disposal of the borrowed stdout wrapper.
        return CameraOutput.Open(redirected: true, pipe.SafePipeHandle.DangerousGetHandle());
#pragma warning restore S3869
    }

    [Theory]
    [InlineData("full")]
    [InlineData("denied")]
    [InlineData("timeout")]
    public async Task DoesNotMaskOutputFailureAfterFirstFrame(string failure)
    {
        const string detail = "private-destination";
        using var stream = new RecordingStream();
        using var output = new CameraOutput(stream);
        Assert.True(await output.WriteAsync(Frame, allowClosedPipe: false, CancellationToken.None));
        int noSpace = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
        stream.Failure = failure switch
        {
            "full" => new IOException(detail, noSpace),
            "denied" => new UnauthorizedAccessException(detail),
            _ => new TimeoutException(detail),
        };
        var error = await Assert.ThrowsAsync<IOException>(() => output.WriteAsync(Frame, allowClosedPipe: true, CancellationToken.None));
        Assert.Contains("输出", error.Message);
        Assert.DoesNotContain(detail, error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelsBlockedWrite(bool timeout)
    {
        var clock = new RtspClock();
        using var stop = new CancellationTokenSource();
        using var stream = new BlockingStream();
        using var output = new CameraOutput(stream, clock);
        var pending = output.WriteAsync(Frame, allowClosedPipe: false, stop.Token);
        try
        {
            await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidOperationException>(() => output.WriteAsync(Frame, true, CancellationToken.None));
            if (timeout)
            {
                clock.Advance(TimeSpan.FromSeconds(20));
                await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            else
            {
                await stop.CancelAsync();
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.Equal(stop.Token, error.CancellationToken);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => output.WriteAsync(Frame, true, CancellationToken.None));
            await Task.Run(output.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(stream.CanWrite);
        }
        finally
        {
            stream.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task TimesOutAtTwentySecondsIncludingFlush()
    {
        var clock = new RtspClock();
        using var stream = new RecordingStream();
        using var output = new CameraOutput(stream, clock);
        stream.BlockFlush = true;
        var pending = output.WriteAsync(Frame, allowClosedPipe: true, CancellationToken.None);
        await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(19));
        Assert.False(pending.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("超时", error.Message);
    }

    private sealed class RecordingStream : MemoryStream
    {
        public int Flushes { get; private set; }
        public Exception? Failure { get; set; }
        public bool BlockFlush { get; set; }
        public TaskCompletionSource Flushing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            Flushing.TrySetResult();
            if (Failure is not null)
                throw Failure;
            return BlockFlush ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken) : Task.CompletedTask;
        }
    }

    private sealed class BlockingStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            Release.Task.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            return ValueTask.CompletedTask;
        }
    }
}
