namespace Faber.Sdk;

/// <summary>Connection settings for a printer backed by a registered driver.</summary>
/// <param name="Host">The network address in the form accepted by the driver.</param>
/// <param name="DeviceId">The backend's identifier for the device, when available.</param>
public sealed record PrinterConnection(string Host, string? DeviceId = null);
