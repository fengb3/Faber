namespace Faber.Sdk;

/// <summary>Optional scoped driver service for one property change or one action on the selected printer.</summary>
public interface IPrinterControlDriver
{
    /// <summary>Checks current availability, sends at most once and reports only evidence for this request.</summary>
    Task<PrinterControlResult> ExecuteAsync(PrinterControlRequest request, CancellationToken cancellationToken);
}

/// <summary>One set (property and value) or invoke (action and named argument) request. IDs are case-sensitive.</summary>
public sealed record PrinterControlRequest(string Operation, string Target, string Name, string Value, string? Argument = null);

/// <summary>Outcome is notSent, rejected, accepted or unknown. Source identifies the driver, transport or printer.</summary>
public sealed record PrinterControlResult(
    string Outcome, string Source, string Message, string? Command = null,
    ControlField[]? Fields = null, ControlReadback? Readback = null);

/// <summary>An original receipt field and its textual value, with credentials removed.</summary>
public sealed record ControlField(string Name, string Value);

/// <summary>A fresh observation after acceptance. Matches is null when comparison is impossible.</summary>
public sealed record ControlReadback(string? Actual, bool? Matches, string? ObservedAt);

/// <summary>Supported operations on the containing entity at the time of inspection.</summary>
public sealed record PrinterControls(ControlDescriptor[] Properties, ControlDescriptor[] Actions);

/// <summary>A property or single-argument action, including current restrictions and accepted input values.</summary>
public sealed record ControlDescriptor(
    string Name, string Type, bool Available, string? Reason = null, string? Unit = null,
    int? Minimum = null, int? Maximum = null, int? Step = null, string[]? Values = null,
    string? Argument = null, string? Description = null);
