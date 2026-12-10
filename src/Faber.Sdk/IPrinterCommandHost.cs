namespace Faber.Sdk;

/// <summary>Host operations used by a driver's command entry points.</summary>
public interface IPrinterCommandHost
{
    /// <summary>Registers a device for the driver, obtains its credential and prints the registration.</summary>
    Task RegisterAsync(string driverKey, string printerName, PrinterConnection connection, bool prompt,
        CancellationToken cancellationToken);

    /// <summary>Binds a matching registration to this invocation before a brand command reads the printer.</summary>
    void SelectPrinter(string driverKey, string printerName);
}
