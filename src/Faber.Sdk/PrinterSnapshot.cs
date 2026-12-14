namespace Faber.Sdk;

/// <summary>A printer status observation. Unavailable fields have null values.</summary>
/// <param name="State">The state reported by the backend.</param>
/// <param name="JobName">The name of the current print job.</param>
/// <param name="ProgressPercent">Print progress from 0 to 100.</param>
/// <param name="Layer">The current layer reported by the printer.</param>
/// <param name="TotalLayers">The total number of layers in the job.</param>
/// <param name="RemainingMinutes">Estimated minutes remaining in the job.</param>
/// <param name="NozzleCelsius">The reported nozzle temperature in degrees Celsius.</param>
/// <param name="BedCelsius">The reported bed temperature in degrees Celsius.</param>
/// <param name="ObservedAt">The time at which the status was observed.</param>
public sealed record PrinterSnapshot(
    string? State, string? JobName, int? ProgressPercent, int? Layer, int? TotalLayers,
    int? RemainingMinutes, double? NozzleCelsius, double? BedCelsius, DateTimeOffset ObservedAt)
{
    /// <summary>Nonzero device task identifier, which can persist after printing.</summary>
    public string? DeviceTaskId { get; init; }
}
