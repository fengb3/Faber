using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;
using SuperCli.Plugins;

namespace Faber;

internal static class PrinterApplication
{
    public static CliApplication Build(CliApplicationBuilder builder)
    {
        CliApplication? app = null;
        // Only scopes owned by SuperCli pair the host scope with the plugin's native DI scope.
        builder.Services.AddSingleton<Func<PluginServiceScope>>(() => app!.CreateAsyncScope());
        builder.Services.AddScoped<PrinterDrivers>();
        builder.Services.AddScoped<CurrentPrinter>();
        builder.Services.ExportScoped<ICurrentPrinter>(sp => sp.GetRequiredService<CurrentPrinter>());
        builder.Services.AddScoped<PrinterCommandHost>();
        builder.Services.ExportScoped<IPrinterCommandHost>(sp => sp.GetRequiredService<PrinterCommandHost>());
        builder.Services.ImportService<IPrinterDriver>();
        return app = builder.Build();
    }
}
