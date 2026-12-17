using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Faber.Drivers.Bambu;

// Keep the two sources separate. An update to either can resolve a previous conflict.
internal sealed record BambuNozzle(decimal? ReportedDiameterMm = null, string? TypeCode = null, bool InvalidDiameter = false)
{
    public int? ExtruderId { get; init; }

    public decimal? TypeDiameterMm => TypeCode is { Length: > 5 } ? ParseDiameter(TypeCode[5..]) : null;

    public bool Conflict => ReportedDiameterMm.HasValue && TypeDiameterMm.HasValue && ReportedDiameterMm != TypeDiameterMm;

    public decimal? DiameterMm => InvalidDiameter || Conflict ? null : ReportedDiameterMm ?? TypeDiameterMm;

    // Studio DevNozzleSystemParser: the flow class and material are independent.
    public string? FlowType => TypeCode?[1] switch
    {
        'S' or 'A' or 'X' => "Standard",
        'H' or 'E' => "High Flow",
        'B' => "E3D High Flow",
        'U' => "TPU High Flow",
        'T' => "TPU285",
        _ => null,
    };

    public string? Material => TypeCode?[2..4] switch
    {
        "00" => "stainlessSteel",
        "01" => "hardenedSteel",
        "05" => "tungstenCarbide",
        _ => null,
    };

    internal BambuNozzle Merge(JsonElement item)
    {
        var next = this;
        if (item.TryGetProperty("diameter", out var diameter))
        {
            var value = ParseDiameter(diameter.ToString());
            next = next with { ReportedDiameterMm = value, InvalidDiameter = value is null };
        }
        if (item.TryGetProperty("type", out var type))
            next = next with { TypeCode = type.ValueKind == JsonValueKind.String ? ParseType(type.GetString()) : null };
        return next;
    }

    internal static decimal? ParseDiameter(string? text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
        && value is > 0 and <= 2 ? value : null;

    private static string? ParseType(string? text) =>
        text is { Length: >= 4 and <= 16 } && text[0] == 'H' && char.IsAsciiLetterUpper(text[1])
        && char.IsAsciiDigit(text[2]) && char.IsAsciiDigit(text[3])
        && (text.Length == 4 || (text[4] == '-' && ParseDiameter(text[5..]).HasValue)) ? text : null;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BambuNozzle))]
internal sealed partial class BambuNozzleJson : JsonSerializerContext;
