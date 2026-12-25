using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SuperCli;
using SuperCli.Plugins;

namespace Faber;

internal static class PrinterApplication
{
    internal static bool IsManagement(string[] route) =>
        route is [var group, ..] && group.Equals("plugin", StringComparison.OrdinalIgnoreCase)
        || route is [var service, var action, ..] && service.Equals("serve", StringComparison.OrdinalIgnoreCase)
            && action.ToLowerInvariant() is "status" or "stop" or "restart";

    internal static string[] PrepareArguments(string[] args)
    {
        if (args is [var group, var action] && group.Equals("printer", StringComparison.OrdinalIgnoreCase)
            && action.Equals("camera", StringComparison.OrdinalIgnoreCase))
            args = [.. args, "--help"];
        bool help = args.Any(arg => arg is "--help" or "-h" or "-?");
        // SuperCli groups have no default action. Keep the group help and route bare serve to start.
        if (!help && args.Length > 0 && args[0].Equals("serve", StringComparison.OrdinalIgnoreCase)
            && (args.Length == 1 || args[1].StartsWith('-')))
            args = ["serve", "start", .. args[1..]];
        if (CameraOptionStart(args) is int start)
        {
            CheckCameraOutput(args, help);
            if (!help)
                CheckCameraOptions(args, start);
        }
        if (help)
            Console.SetOut(new PrinterHelpWriter(Console.Out));
        return args;
    }

    // SuperCli strips --output and defaults to JSON before command filters run.
    // Skip the global option between path segments without mistaking other commands' values for a route.
    private static int? CameraOptionStart(string[] args)
    {
        int index = 0;
        string? Segment()
        {
            while (index < args.Length && args[index] == "--output")
                index += 2;
            return index < args.Length ? args[index++] : null;
        }

        if (!string.Equals(Segment(), "printer", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Segment(), "camera", StringComparison.OrdinalIgnoreCase))
            return null;
        string? action = Segment();
        return string.Equals(action, "snapshot", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, "live", StringComparison.OrdinalIgnoreCase) ? index : null;
    }

    private static void CheckCameraOutput(string[] args, bool help)
    {
        // SuperCli parses the format before displaying help, even when a help flag is the value.
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--output" && (!help || i + 1 == args.Length || args[i + 1] is not ("json" or "markdown")))
                throw new ArgumentException("相机输出为 H.264 二进制数据，请移除 --output 并使用管道或重定向。");
        }
    }

    private static void CheckCameraOptions(string[] args, int start)
    {
        // Both named options consume a value, which may itself look like an option.
        for (int index = start; index < args.Length; index += 2)
        {
            string option = args[index];
            if (option.Equals("--save", StringComparison.OrdinalIgnoreCase)
                || option.StartsWith("--save=", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("已移除 --save，请使用管道或重定向保存 H.264 原始数据。");
            if (index + 1 == args.Length || (!option.Equals("--printerName", StringComparison.OrdinalIgnoreCase)
                && !option.Equals("--camera", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("请用 --printerName 指定打印机别名，可选用 --camera 指定完整镜头 ID。");
        }
    }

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
        builder.Services.AddScoped<PrinterSession>();
        builder.Services.TryAddSingleton<Func<CameraOutput>>(CameraOutput.Open);
        builder.Services.ImportService<IPrinterDriver>();
        builder.Services.ImportService<IPrinterStatusPolicy>();
        builder.Services.ImportService<IPrinterProbeDriver>();
        builder.Services.ImportService<IPrinterStorageDriver>();
        builder.Services.ImportService<IPrinterJobDriver>();
        builder.Services.ImportService<IPrinterJobObjectDriver>();
        builder.Services.ImportService<IPrinterControlDriver>();
        builder.Services.ImportService<IPrinterCameraDriver>();
        builder.Services.ImportService<IPrinterCameraStreamDriver>();
        builder.Services.ImportService<IPrinterWatchDriver>();
        return app = builder.Build();
    }
}
