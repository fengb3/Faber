using System.Globalization;
using Faber.Sdk;
using SuperCli.Attributes;

namespace Faber;

[Output]
internal sealed record SavedCameraSnapshot(string CameraId, string ObservedAt, string Save);

internal static class CameraSnapshotFile
{
    private const int MaxSize = 8 * 1024 * 1024;

    internal static string CheckPath(string save)
    {
        if (string.IsNullOrWhiteSpace(save) || !(save.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || save.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("请用 --save 指定要新建的 .jpg 或 .jpeg 文件。", nameof(save));

        string path = Path.GetFullPath(save);
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new IOException("截图目标目录不存在或无法访问。");
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("截图目标已存在，请用 --save 指定新文件。");
        return path;
    }

    internal static async Task SaveAsync(CameraSnapshot snapshot, string? camera, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] jpeg = Validate(snapshot, camera);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        bool created = false;
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true))
            {
                created = true;
                await file.WriteAsync(jpeg, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            created = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("保存截图失败。请检查目录权限、可用空间和目标文件是否已存在。", ex);
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }

    private static byte[] Validate(CameraSnapshot snapshot, string? camera)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.CameraId)
            || !snapshot.CameraId.StartsWith("cameras/", StringComparison.Ordinal) || snapshot.CameraId.AsSpan("cameras/".Length).IsWhiteSpace()
            || (camera is not null && snapshot.CameraId != camera)
            || !DateTimeOffset.TryParseExact(snapshot.ObservedAt, "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidOperationException("驱动返回的镜头 ID 或截图时间无效。");

        string encoded = snapshot.JpegBase64;
        if (string.IsNullOrEmpty(encoded) || encoded.Length > ((MaxSize + 2) / 3) * 4)
            throw InvalidImage();

        var buffer = new byte[Math.Min(MaxSize, encoded.Length / 4 * 3)];
        if (!Convert.TryFromBase64String(encoded, buffer, out int size) || size < 4
            || buffer[0] != 0xff || buffer[1] != 0xd8 || buffer[size - 2] != 0xff || buffer[size - 1] != 0xd9)
            throw InvalidImage();
        return buffer[..size];
    }

    private static InvalidOperationException InvalidImage() => new("驱动返回的截图无效或超过 8 MiB。");
}
