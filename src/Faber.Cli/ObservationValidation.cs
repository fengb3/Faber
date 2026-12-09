using System.Globalization;
using System.Text.Json;
using Faber.Sdk;

namespace Faber;

internal static class ObservationValidation
{
    public static void Check(PrinterObservation? observation, string[] requested)
    {
        static InvalidOperationException Invalid() => new("驱动返回了无效的组件快照。");
        if (observation?.Sections is null || observation.Entities is null || observation.Relations is null ||
            !DateTimeOffset.TryParseExact(observation.ObservedAt, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) throw Invalid();
        var pending = requested.ToHashSet(StringComparer.Ordinal);
        foreach (var section in observation.Sections)
            if (section is null || !pending.Remove(section.Section) ||
                section.Coverage is not ("complete" or "partial" or "unsupported")) throw Invalid();
        if (pending.Count != 0) throw Invalid();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in observation.Entities)
        {
            if (entity is null || string.IsNullOrWhiteSpace(entity.Id) || !ids.Add(entity.Id) || entity.Components is null)
                throw Invalid();
            var types = new HashSet<string>(StringComparer.Ordinal);
            foreach (var component in entity.Components)
            {
                if (component is null || component.SchemaVersion < 1 || string.IsNullOrWhiteSpace(component.Type) ||
                    !types.Add(component.Type) || component.PayloadJson is null) throw Invalid();
                try
                {
                    using var json = JsonDocument.Parse(component.PayloadJson);
                    if (json.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
                }
                catch (JsonException) { throw Invalid(); }
            }
        }
        if (!ids.Contains("printer") || observation.Relations.Any(r => r is null || string.IsNullOrWhiteSpace(r.Kind) ||
            !ids.Contains(r.From) || !ids.Contains(r.To))) throw Invalid();
    }
}
