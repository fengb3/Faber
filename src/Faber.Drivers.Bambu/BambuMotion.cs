using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed class BambuMotion
{
    private uint? homeFlag;

    public bool HasEvidence => homeFlag.HasValue;

    public void Merge(JsonElement print)
    {
        if (!print.TryGetProperty("home_flag", out var field))
            return;

        // X2D can serialize the 32-bit bitmask as a signed integer. Keep treating
        // -1 as unknown so an ambiguous reading cannot unlock all three axes.
        homeFlag = field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out long flag)
            && flag is >= int.MinValue and <= uint.MaxValue and not -1
            ? unchecked((uint)flag)
            : null;
    }

    public void AddEntities(SnapshotBuilder builder, string? state)
    {
        builder.Root.Add("bambu.motion", 1, new BambuMotionState(state), BambuMotionJson.Default.BambuMotionState);
        AddAxis(builder, "motion/x", 1);
        AddAxis(builder, "motion/y", 2);
        AddAxis(builder, "motion/z", 4);
    }

    // Studio treats an explicitly reported zero as all axes homed.
    internal bool? Homed(uint mask) => homeFlag is uint flag ? flag == 0 || (flag & mask) != 0 : null;

    private void AddAxis(SnapshotBuilder builder, string id, uint mask)
    {
        builder.Root.AddChild(id).Add("bambu.axis", 1, new BambuAxis(null, "mm", Homed(mask)),
            BambuMotionJson.Default.BambuAxis);
    }
}

internal sealed record BambuMotionState(string? State);

internal sealed record BambuAxis(double? Position, string Unit, bool? Homed);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BambuMotionState))]
[JsonSerializable(typeof(BambuAxis))]
internal sealed partial class BambuMotionJson : JsonSerializerContext;
