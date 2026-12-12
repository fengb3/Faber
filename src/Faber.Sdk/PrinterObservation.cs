namespace Faber.Sdk;

/// <summary>The distinct sections requested in one observation. An empty list requests discovery only.</summary>
public sealed record PrinterReadRequest(string[] Sections);

/// <summary>One observation of a printer and its requested components.</summary>
/// <param name="ObservedAt">Time of the observation in round-trip (O) format, including its UTC offset.</param>
/// <param name="Sections">The coverage achieved for each requested section.</param>
/// <param name="Entities">The printer root and any observed hardware, identified by stable IDs.</param>
/// <param name="Relations">Links between entities included in this observation.</param>
public sealed record PrinterObservation(
    string ObservedAt,
    SectionResult[] Sections,
    PrinterEntity[] Entities,
    PrinterRelation[] Relations)
{
    /// <summary>The queryable sections discovered for the current printer.</summary>
    public string[] AvailableSections { get; init; } = [];

    /// <summary>Whether the discovery list is complete or partial.</summary>
    public string AvailableSectionsCoverage { get; init; } = "partial";
}

/// <summary>Coverage is complete, partial, or unsupported for a requested section.</summary>
public sealed record SectionResult(string Section, string Coverage);

/// <summary>An entity identified independently of ordering, carrying zero or more components.</summary>
public sealed record PrinterEntity(string Id, PrinterComponent[] Components);

/// <summary>A namespaced, versioned component with a JSON object payload.</summary>
public sealed record PrinterComponent(string Type, int SchemaVersion, string PayloadJson);

/// <summary>An explicit directed link between two entities in the same observation.</summary>
public sealed record PrinterRelation(string From, string Kind, string To);
