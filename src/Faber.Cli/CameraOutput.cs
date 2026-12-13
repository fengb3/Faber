using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Faber;

internal sealed partial class CameraOutput(Stream stream, TimeProvider? clock = null) : IDisposable
{
    private const int StdOutputHandle = -11;
    private int busy;

    internal static CameraOutput Open() =>
        Open(Console.IsOutputRedirected, OperatingSystem.IsWindows() ? GetStdHandle(StdOutputHandle) : 1);

    [SuppressMessage("Usage", "MA0054", Justification = "Do not expose output paths or handle diagnostics.")]
    internal static CameraOutput Open(bool redirected, nint stdout)
    {
        if (!redirected)
            throw new InvalidOperationException("相机输出为 H.264 二进制数据，请使用管道或重定向到文件。");

        try
        {
            // Console.OpenStandardOutput suppresses broken pipes. Borrow the process handle directly.
            var handle = new SafeFileHandle(stdout, ownsHandle: false);
            return new CameraOutput(new FileStream(handle, FileAccess.Write, bufferSize: 1, isAsync: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException("无法打开相机标准输出，请检查管道或重定向目标。");
        }
    }

    internal async Task<bool> WriteAsync(ReadOnlyMemory<byte> bytes, bool allowClosedPipe, CancellationToken token)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0)
            throw new InvalidOperationException("相机输出正在写入或已停止。");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), clock ?? TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        var ct = stop.Token;
        WriteResult result;
        try
        {
            // A synchronous pipe can block before WriteAsync even returns. Release the session
            // independently, and never admit another frame after a timeout or cancellation.
            var write = Task.Run(() => WriteFrameAsync(bytes, ct), ct);
            result = await write.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            result = WriteResult.TimedOut;
        }

        if (result == WriteResult.TimedOut)
            throw new IOException("相机输出写入超时，请检查接收程序。");
        if (result == WriteResult.ClosedPipe && allowClosedPipe)
            return false;
        if (result != WriteResult.Completed)
            throw new IOException("相机输出失败，请检查管道、写入权限和可用空间。");

        Volatile.Write(ref busy, 0);
        return true;
    }

    private async Task<WriteResult> WriteFrameAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        try
        {
            await stream.WriteAsync(bytes, token);
            await stream.FlushAsync(token);
            return WriteResult.Completed;
        }
        catch (TimeoutException)
        {
            return WriteResult.TimedOut;
        }
        catch (IOException ex) when (IsClosedPipe(ex))
        {
            return WriteResult.ClosedPipe;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException)
        {
            return WriteResult.Failed;
        }
    }

    private static bool IsClosedPipe(IOException error)
    {
        const int brokenPipe = unchecked((int)0x8007006D);
        const int noData = unchecked((int)0x800700E8);
        const int pipeNotConnected = unchecked((int)0x800700E9);
        const int unixEpipe = 32;
        return OperatingSystem.IsWindows()
            ? error.HResult is brokenPipe or noData or pipeNotConnected
            : error.HResult == unixEpipe;
    }

    public void Dispose() => stream.Dispose();

    private enum WriteResult { Completed, ClosedPipe, TimedOut, Failed }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetStdHandle(int handle);
}
