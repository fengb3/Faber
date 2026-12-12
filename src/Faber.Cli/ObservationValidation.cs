using System.Globalization;
using System.Text.Json;
using Faber.Sdk;

namespace Faber;

internal static class ObservationValidation
{
    public static void Check(PrinterObservation? observation, string[] requested)
    {
        if (observation?.Sections is null || observation.Entities is null || observation.Relations is null ||
            !DateTimeOffset.TryParseExact(observation.ObservedAt, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) throw Invalid();

        CheckAvailableSections(observation.AvailableSections, observation.AvailableSectionsCoverage);
        CheckSections(observation.Sections, requested);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in observation.Entities)
        {
            if (entity is null || string.IsNullOrWhiteSpace(entity.Id) || !ids.Add(entity.Id) || entity.Components is null)
                throw Invalid();
            CheckComponents(entity.Components);
        }
        if (!ids.Contains("printer") || observation.Relations.Any(r => r is null || string.IsNullOrWhiteSpace(r.Kind) ||
            !ids.Contains(r.From) || !ids.Contains(r.To))) throw Invalid();
    }

    private static void CheckAvailableSections(string[]? sections, string? coverage)
    {
        if (sections is null || coverage is not ("complete" or "partial"))
            throw Invalid();

        if (sections.Any(string.IsNullOrWhiteSpace) || sections.Distinct(StringComparer.Ordinal).Count() != sections.Length)
            throw Invalid();
    }

    private static void CheckSections(SectionResult[] sections, string[] requested)
    {
        var expected = requested.ToHashSet(StringComparer.Ordinal);
        if (sections.Length != expected.Count ||
            sections.Any(section => section is null || section.Coverage is not ("complete" or "partial" or "unsupported")) ||
            !expected.SetEquals(sections.Select(section => section.Section)))
            throw Invalid();
    }

    private static void CheckComponents(PrinterComponent[] components)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in components)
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

    private static InvalidOperationException Invalid() => new("驱动返回了无效的组件快照。");
}
