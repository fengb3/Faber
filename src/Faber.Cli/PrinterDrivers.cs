using Faber.Drivers.Bambu;
using Faber.Drivers.Moonraker;
using Faber.Sdk;

namespace Faber;

internal sealed record PrinterDriverRegistration(IPrinterDriver Driver, PrinterAccessCodeInput? AccessCodeInput = null,
    Func<string, string, bool>? IsSameCredentialEndpoint = null)
{
    public string? ReadCredential(string? savedAccessCode) =>
        AccessCodeInput is { } input ? input.ReadForStatus(savedAccessCode) : savedAccessCode;
}

internal sealed class PrinterDrivers(IEnumerable<PrinterDriverRegistration> drivers)
{
    public static PrinterDrivers BuiltIn { get; } = new([
        new(new BambuLanDriver(), PrinterAccessCodeInput.BambuLan),
        new(new MoonrakerDriver(), PrinterAccessCodeInput.Moonraker, MoonrakerDriver.HasSameEndpoint)
    ]);

    private readonly PrinterDriverRegistration[] available = drivers.ToArray();
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public PrinterDriverRegistration Resolve(string id, string via)
    {
        var matching = available.Where(registration => Names.Equals(registration.Driver.Id, id)).ToArray();
        if (matching.Length == 0)
            throw new ArgumentException($"当前版本的 --driver 仅支持 {string.Join("、", available.Select(registration => registration.Driver.Id).Distinct(Names))}。");

        return matching.SingleOrDefault(registration => Names.Equals(registration.Driver.Via, via))
            ?? throw new ArgumentException($"当前版本的 --via 仅支持 {string.Join("、", matching.Select(registration => registration.Driver.Via))}。");
    }
}
