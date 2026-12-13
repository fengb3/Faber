using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Faber;

internal static partial class WatchOutput
{
    private const int StdOutputHandle = -11;
    private const uint FileTypePipe = 3;

    // Console.OpenStandardOutput swallows broken pipes. Borrow stdout so a disconnected
    // reader ends the watch on its next write, without closing the process handle.
    internal static TextWriter Open()
    {
        nint stdout = 1;
        if (OperatingSystem.IsWindows())
        {
            stdout = GetStdHandle(StdOutputHandle);
            if (GetFileType(stdout) != FileTypePipe)
                return Console.Out;
        }

        var handle = new SafeFileHandle(stdout, ownsHandle: false);
        var stream = new FileStream(handle, FileAccess.Write, bufferSize: 1, isAsync: false);
        return new StreamWriter(stream);
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetFileType(nint handle);
}
