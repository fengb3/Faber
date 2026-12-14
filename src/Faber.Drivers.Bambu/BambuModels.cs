namespace Faber.Drivers.Bambu;

internal static partial class BambuModels
{
    public static BambuModel? Resolve(string? printerType, string? prefix)
    {
        var prefixMatches = Array.FindAll(Models, model => model.Prefix == prefix);
        if (printerType is null)
            return prefixMatches.Length == 1 ? prefixMatches[0] : null;

        var candidates = prefixMatches.Length > 0 ? prefixMatches : Models;
        var typeMatches = Array.FindAll(candidates, model =>
            model.Id == printerType ||
            model.PrinterType == printerType ||
            model.Subseries.Contains(printerType, StringComparer.Ordinal));
        return typeMatches.Length == 1 ? typeMatches[0] : null;
    }
}

internal sealed record BambuModel(
    string Id,
    string PrinterType,
    string Prefix,
    IReadOnlyList<string> Subseries,
    bool? SupportsFdm,
    BambuChamberCapabilities Chamber,
    int? BedLevelingModes,
    IReadOnlyList<BambuFanMapping> FanMappings);

internal sealed record BambuChamberCapabilities(
    bool? SupportsChamber,
    bool? SupportsChamberTemperatureDisplay,
    bool? SupportsChamberTemperatureEdit);

internal sealed record BambuFanMapping(
    int Mode,
    int PartId,
    int? SubMode,
    BambuFanPosition? Position,
    BambuFanPurpose Purpose);

internal enum BambuFanPosition
{
    Left,
    Right,
}

internal enum BambuFanPurpose
{
    Auxiliary,
    Heating,
    Filter,
    Chamber,
    Exhaust,
}
