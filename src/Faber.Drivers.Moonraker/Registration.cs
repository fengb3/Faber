using Faber.Drivers.Moonraker;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<ICurrentPrinter>();
        services.ImportService<IPrinterCommandHost>();
        services.AddScoped<MoonrakerDriver>();
        services.ExportScoped<IPrinterStatusPolicy>(sp => sp.GetRequiredService<MoonrakerDriver>(), key: MoonrakerDriver.DriverKey);
        services.ExportScoped<IPrinterProbeDriver>(sp => sp.GetRequiredService<MoonrakerDriver>(), key: MoonrakerDriver.DriverKey);
        services.ExportScoped<IPrinterDriver>(sp => sp.GetRequiredService<MoonrakerDriver>(), key: MoonrakerDriver.DriverKey);
    }
}
