namespace Faber.Sdk;

/// <summary>Optional service preconditions for status and connection monitoring, keyed like IPrinterDriver.</summary>
public interface IPrinterStatusPolicy
{
    /// <summary>Whether service reads require a device ID in addition to a valid registration.</summary>
    bool RequiresDeviceId { get; }

    /// <summary>Service deadline in seconds, before the transport times out. The host caps this at 19.</summary>
    int TimeoutSeconds { get; }
}
