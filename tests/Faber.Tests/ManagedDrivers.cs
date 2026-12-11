using Faber.Credentials;
using Faber.Drivers.Bambu;
using Faber.Drivers.Moonraker;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Faber.Tests;

// Real protocol validation, without a network target or a native library for storage-only tests.
internal sealed class FixedPrinter(string? code = null) : ICurrentPrinter
{
    public PrinterTarget GetTarget(string expectedDriverKey) => new("bench", new("printer.local", "TEST123"));
    public string? ReadCredential(string expectedDriverKey) => code;
}

internal static class ManagedDrivers
{
    public static PrinterDrivers Create(params (string Key, IPrinterDriver Driver)[] entries)
    {
        var services = new ServiceCollection();
        foreach (var entry in entries) services.AddKeyedSingleton(entry.Key, entry.Driver);
        return new(services.BuildServiceProvider(), new(entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal)));
    }

    public static PrinterDrivers BuiltIn { get; } = Create(("bambu/lan", new BambuLanDriver(new FixedPrinter())),
        ("moonraker/lan", new MoonrakerDriver(new FixedPrinter())));

    public static PrinterRegistry Registry(string directory, IPrinterCredentialStore? credentials = null) =>
        new(directory, credentials, BuiltIn);
}
