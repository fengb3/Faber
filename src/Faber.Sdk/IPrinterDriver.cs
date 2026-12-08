namespace Faber.Sdk;

/// <summary>Validates connections and reads status for a printer backend.</summary>
public interface IPrinterDriver
{
    /// <summary>The stable identifier of the backend.</summary>
    string Id { get; }

    /// <summary>The stable identifier of the connection method supported by this implementation.</summary>
    string Via { get; }

    /// <summary>Validates saved connection settings without contacting the printer.</summary>
    /// <exception cref="ArgumentException">The settings cannot be stored for this backend.</exception>
    void ValidateConnection(PrinterConnection connection);

    /// <summary>Reads the printer's current status using the supplied connection.</summary>
    /// <param name="connection">The settings of the printer to query.</param>
    /// <param name="readCredential">Provides the saved credential on demand, or null if none is saved.</param>
    /// <param name="cancellationToken">Cancels the status query.</param>
    /// <returns>A snapshot of the fields reported by the backend.</returns>
    Task<PrinterSnapshot> ReadStatusAsync(PrinterConnection connection, Func<string?> readCredential,
        CancellationToken cancellationToken = default);
}
