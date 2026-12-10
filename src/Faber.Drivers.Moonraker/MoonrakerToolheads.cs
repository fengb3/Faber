using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Moonraker;

internal sealed record MoonrakerToolheads(bool HasToolhead, string[] Extruders)
{
    internal static MoonrakerToolheads Parse(JsonElement response)
    {
        var objects = MoonrakerStatus.Property(MoonrakerStatus.Property(response, "result"), "objects");
        if (objects.ValueKind != JsonValueKind.Array)
            throw new IOException("Moonraker 返回的响应缺少打印机对象清单。");

        var extruders = new SortedSet<string>(StringComparer.Ordinal);
        bool hasHead = false;
        foreach (var item in objects.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new IOException("Moonraker 返回的打印机对象名称无效。");

            var name = item.GetString()!;
            if (name == "toolhead")
                hasHead = true;
            else if (name == "extruder" || (name.StartsWith("extruder", StringComparison.Ordinal)
                && name.Length > 8 && name.AsSpan(8).IndexOfAnyExceptInRange('0', '9') < 0))
                extruders.Add(name);
        }
        return new(hasHead, extruders.ToArray());
    }

    internal void AddQueryFields(List<string> fields, bool includesStatus)
    {
        if (HasToolhead)
            fields.Add("toolhead=extruder");

        foreach (var extruder in Extruders)
            if (!includesStatus || extruder != "extruder")
                fields.Add($"{extruder}=temperature");
    }

    internal string AddTo(SnapshotBuilder snapshot, JsonElement response)
    {
        var status = MoonrakerStatus.Property(MoonrakerStatus.Property(response, "result"), "status");
        if (response.ValueKind != JsonValueKind.Undefined && status.ValueKind != JsonValueKind.Object)
            throw new IOException("Moonraker 返回的响应缺少状态数据。请检查 Klipper 是否就绪。");

        var head = HasToolhead ? snapshot.Root.AddChild("toolhead", FaberComponents.Toolhead) : null;
        var headReading = MoonrakerStatus.Property(status, "toolhead");
        var active = MoonrakerStatus.Text(headReading, "extruder");
        bool complete = !HasToolhead || headReading.ValueKind == JsonValueKind.Object;

        foreach (var extruder in Extruders)
        {
            // Klipper identifies the active extruder, but does not report where other hotends are mounted.
            var parent = extruder == active && head is not null ? head : snapshot.Root;
            var nozzle = parent.AddChild(extruder, FaberComponents.Nozzle);
            var reading = MoonrakerStatus.Property(status, extruder);
            if (reading.ValueKind != JsonValueKind.Object)
                complete = false;
            if (MoonrakerStatus.Number(reading, "temperature") is { } celsius)
                nozzle.Add(FaberComponents.Temperature, new Temperature(celsius));
        }

        return complete ? "complete" : "partial";
    }
}
