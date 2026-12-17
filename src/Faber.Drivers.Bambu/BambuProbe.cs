using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed partial class BambuReports
{
    private static readonly string[] PartSections = ["temperatures", "fans", "lights", "feeders", "cameras"];
    private readonly HashSet<string> observedSections = new(StringComparer.Ordinal);

    // A probe may finish with just a delta. Do not turn an absent topic into an empty inventory.
    private void TrackSections(JsonElement print)
    {
        if (!IncludeJob) return;
        if (print.TryGetProperty("lights_report", out _)) observedSections.Add("lights");
        if (print.TryGetProperty("ams", out _)) observedSections.Add("feeders");
        if (print.TryGetProperty("ipcam", out _)) observedSections.Add("cameras");
        if (print.TryGetProperty("bed_temper", out _) || print.TryGetProperty("bed_target_temper", out _)
            || print.TryGetProperty("chamber_temper", out _) || print.TryGetProperty("ctt", out _))
            observedSections.Add("temperatures");
        if (!print.TryGetProperty("device", out var device) || device.ValueKind != JsonValueKind.Object) return;
        if (device.TryGetProperty("airduct", out _)) observedSections.Add("fans");
        if (device.TryGetProperty("bed_temp", out _) || device.TryGetProperty("ctc", out _)
            || device.TryGetProperty("nozzle", out _) || device.TryGetProperty("extruder", out _))
            observedSections.Add("temperatures");
    }

    internal PrinterObservation ObserveProbe()
    {
        var sections = hasFullReadings ? PartSections : PartSections.Where(observedSections.Contains);
        var observation = Observe(["status", "errors", .. sections], probe: true);
        // The probe exposes portable read-only components. Keep inspect's vendor schemas unchanged.
        return observation with
        {
            Entities = observation.Entities.Select(e => e with
            {
                Components = e.Components.Select(c => c.Type switch
                {
                    "bambu.temperature" => c with { Type = "faber.thermal-zone" },
                    "bambu.light" => c with { Type = "faber.light" },
                    "bambu.fan" => c with { Type = "faber.fan" },
                    _ => c
                }).ToArray()
            }).ToArray()
        };
    }
}
