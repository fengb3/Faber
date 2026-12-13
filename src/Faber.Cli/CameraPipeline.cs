using System.Text.Json;
using System.Text.Json.Nodes;
using Faber.Sdk;

namespace Faber;

internal static class CameraPipeline
{
    internal const string MissingService = "当前驱动不支持相机原始数据输出，请更新驱动。";

    internal static async Task RunAsync(IPrinterCameraStreamDriver driver, string? cameraId, bool live,
        CameraOutput output, CancellationToken token)
    {
        bool first = true;
        do
        {
            token.ThrowIfCancellationRequested();
            var frame = live ? await driver.NextAsync(cameraId, token) : await driver.SnapshotAsync(cameraId, token);
            token.ThrowIfCancellationRequested();
            byte[] bytes = CameraFrameValidation.Decode(frame, cameraId, first);
            if (!await output.WriteAsync(bytes, allowClosedPipe: live && !first, token))
                return;
            cameraId ??= frame.CameraId;
            first = false;
        }
        while (live);
    }

    internal static PrinterObservation DisableUnavailableOperations(PrinterObservation observation) =>
        observation with
        {
            Entities = observation.Entities.Select(entity => entity with
            {
                Components = entity.Components.Select(DisableCamera).ToArray()
            }).ToArray()
        };

    private static PrinterComponent DisableCamera(PrinterComponent component)
    {
        if (component.Type != FaberComponents.Camera.Type || component.SchemaVersion != FaberComponents.Camera.Version)
            return component;

        // Edit just the known flags. Drivers can include additional fields or reasons for a disabled operation.
        var payload = JsonNode.Parse(component.PayloadJson)!.AsObject();
        bool snapshot = payload["snapshot"]?.GetValueKind() == JsonValueKind.True;
        bool live = payload["live"]?.GetValueKind() == JsonValueKind.True;
        if (!snapshot && !live)
            return component;
        if (snapshot)
            payload["snapshot"] = false;
        if (live)
            payload["live"] = false;
        string? reason = payload["reason"]?.ToString();
        payload["reason"] = string.IsNullOrWhiteSpace(reason) ? MissingService : $"{reason} {MissingService}";
        return component with { PayloadJson = payload.ToJsonString() };
    }
}
