namespace Faber.Sdk;

/// <summary>Optional active status probe with transport-independent failure reporting.</summary>
public interface IPrinterProbeDriver
{
    /// <summary>Read a fresh status from the selected target after checking its protocol identity.</summary>
    Task<PrinterProbe> ProbeAsync(CancellationToken cancellationToken);
}

/// <summary>Return either an observation or a failure category. Never include diagnostics or credentials.</summary>
public sealed record PrinterProbe(PrinterObservation? Observation, ProbeFailure? Failure);

/// <summary>Failures recognized by the driver before crossing the native plugin boundary.</summary>
public enum ProbeFailure
{
    /// <summary>No communication or no response before the deadline.</summary>
    Transport,
    /// <summary>The endpoint rejected the supplied credential.</summary>
    Authentication,
    /// <summary>Access was denied.</summary>
    Permission,
    /// <summary>The certificate or peer identity did not match.</summary>
    Certificate,
    /// <summary>The service returned an invalid response.</summary>
    Protocol,
    /// <summary>Invalid connection settings.</summary>
    Configuration,
    /// <summary>Required registration details have not been supplied.</summary>
    MissingConfiguration,
    /// <summary>The required credential is absent.</summary>
    MissingCredential,
    /// <summary>No compatible driver is installed.</summary>
    DriverUnavailable,
    /// <summary>No more specific cause was identified.</summary>
    Unknown
}
