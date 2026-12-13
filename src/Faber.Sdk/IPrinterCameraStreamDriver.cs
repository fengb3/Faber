namespace Faber.Sdk;

/// <summary>Optional raw camera operations scoped to one printer. Authorize snapshot and live access independently.</summary>
public interface IPrinterCameraStreamDriver
{
    /// <summary>Returns one fresh key frame. A null ID requests selection by the driver.</summary>
    Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token);

    /// <summary>Reads one live frame per serial call, starting with a key frame. The first call fixes the camera for this scope.</summary>
    Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token);
}

/// <summary>One h264-annex-b access unit with its full camera ID and round-trip timestamp. Base64 is for plugin transport only.</summary>
public sealed record CameraStreamFrame(string CameraId, string ObservedAt, string Format, bool IsKeyFrame, string DataBase64);
