namespace Faber.Sdk;

/// <summary>Optional media operations scoped to the selected printer. Inspect the cameras section for IDs.</summary>
public interface IPrinterCameraDriver
{
    /// <summary>Captures a fresh JPEG. A null ID requests selection by the driver.</summary>
    Task<CameraSnapshot> SnapshotAsync(string? cameraId, CancellationToken token);

    /// <summary>Plays a foreground stream until the viewer closes. A null ID requests selection by the driver.</summary>
    Task LiveAsync(string? cameraId, CancellationToken token);
}

/// <summary>One fresh JPEG and its full camera entity ID and round-trip observation timestamp.</summary>
public sealed record CameraSnapshot(string CameraId, string ObservedAt, string JpegBase64);
