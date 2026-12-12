namespace Faber.Sdk;

/// <summary>Optional scoped source of status, temperatures and errors from one continuous session.</summary>
public interface IPrinterWatchDriver
{
    /// <summary>Reads the initial observation, then one changed observation per consecutive call.</summary>
    Task<PrinterObservation> NextAsync(CancellationToken token);
}
