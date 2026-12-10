namespace Faber.Sdk;

/// <summary>A printer protocol exposed as a keyed plugin service (for example, bambu/lan).</summary>
public interface IPrinterDriver
{
    /// <summary>Describes credential input, or null when the driver does not accept saved credentials.</summary>
    CredentialInput? CredentialInput { get; }

    /// <summary>Validates connection settings offline, before any printer is bound to the scope.</summary>
    ConnectionCheck CheckConnection(PrinterConnection connection);

    /// <summary>Collects the requested sections from the printer selected for this scope.</summary>
    Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken);
}

/// <summary>Access to the host's selected registration, limited to the expected driver key.</summary>
public interface ICurrentPrinter
{
    /// <summary>Returns the selected target after checking that its driver matches.</summary>
    PrinterTarget GetTarget(string expectedDriverKey);

    /// <summary>Reads the selected printer's credential on demand, after checking its driver and connection.</summary>
    string? ReadCredential(string expectedDriverKey);
}

/// <summary>The selected printer's alias and connection settings.</summary>
public sealed record PrinterTarget(string Name, PrinterConnection Connection);

/// <summary>The validation error, if any, and the canonical endpoint used to determine whether credentials still apply.</summary>
public sealed record ConnectionCheck(string? Error, string? CredentialEndpoint);

/// <summary>Configures the host's environment and interactive credential input for a driver.</summary>
public sealed record CredentialInput(
    string EnvironmentVariable,
    string Prompt,
    string EmptyInputMessage,
    string? MissingForStatusMessage);
