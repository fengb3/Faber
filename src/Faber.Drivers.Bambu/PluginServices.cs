using Faber.Drivers.Bambu;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<ICurrentPrinter>();
        services.ImportService<IPrinterCommandHost>();
        services.AddScoped<BambuLanDriver>();
        services.AddScoped(sp => new BambuStorage(sp.GetRequiredService<ICurrentPrinter>()));
        services.AddScoped(sp => new BambuJobs(sp.GetRequiredService<ICurrentPrinter>(), sp.GetRequiredService<BambuStorage>()));
        services.ExportScoped<IPrinterStorageDriver>(sp => sp.GetRequiredService<BambuStorage>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterJobDriver>(sp => sp.GetRequiredService<BambuJobs>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterJobObjectDriver>(sp => sp.GetRequiredService<BambuJobs>(), key: BambuLanDriver.DriverKey);
        services.AddScoped(sp => new BambuControlDriver(sp.GetRequiredService<ICurrentPrinter>()));
        services.AddScoped(sp => new BambuWatch(sp.GetRequiredService<ICurrentPrinter>()));
        services.AddScoped(sp => new BambuCameraDriver(sp.GetRequiredService<ICurrentPrinter>()));
        services.ExportScoped<IPrinterStatusPolicy>(sp => sp.GetRequiredService<BambuLanDriver>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterProbeDriver>(sp => sp.GetRequiredService<BambuLanDriver>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterDriver>(
            sp => sp.GetRequiredService<BambuLanDriver>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterControlDriver>(
            sp => sp.GetRequiredService<BambuControlDriver>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterWatchDriver>(
            sp => sp.GetRequiredService<BambuWatch>(), key: BambuLanDriver.DriverKey);
        services.ExportScoped<IPrinterCameraStreamDriver>(
            sp => sp.GetRequiredService<BambuCameraDriver>(), key: BambuLanDriver.DriverKey);
    }
}
