using Faber;
using Faber.Registry;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;
using SuperCli.Exceptions;

[assembly: CliDescription("登记本机的 3D 打印机，通过驱动查询状态和部件。")]

try
{
    // StreamWriter defaults to UTF-8 without a BOM. Leave attached terminals on their own code page.
    if (Console.IsOutputRedirected)
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
    if (Console.IsErrorRedirected)
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    if (args is [var group, var action] && group.Equals("printer", StringComparison.OrdinalIgnoreCase)
        && action.Equals("camera", StringComparison.OrdinalIgnoreCase))
        args = [.. args, "--help"];
    if (args.Any(arg => arg is "--help" or "-h" or "-?"))
        Console.SetOut(new PrinterHelpWriter(Console.Out));

    var builder = CliApplication.CreateBuilder();
    if (Console.IsOutputRedirected)
        builder.Services.AddSingleton<Func<TextWriter>>(WatchOutput.Open);
    builder.Services.AddSingleton(DriverCatalog.Load(builder));
    builder.Services.AddScoped(sp => new PrinterRegistry(sp.GetRequiredService<PrinterDrivers>()));
    var app = PrinterApplication.Build(builder);
    int exitCode = 1;
    try
    {
        exitCode = await app.RunAsync(args);
    }
    finally
    {
        try
        {
            await app.DisposeAsync();
        }
        catch (Exception)
        {
            // SuperCli can report a child scope's cleanup failure again during application shutdown.
            // Keep the command's error or cancellation and never print raw plugin teardown diagnostics.
            if (exitCode == 0)
            {
                await Console.Error.WriteLineAsync("关闭打印机驱动失败。");
                exitCode = 1;
            }
        }
    }
    return exitCode;
}
catch (OperationCanceledException)
{
    await Console.Error.WriteLineAsync("查询已取消。");
    return 130;
}
catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                              or UnauthorizedAccessException or TimeoutException or PluginServiceException or PluginConfigurationException)
{
    await Console.Error.WriteLineAsync(ex is PluginServiceException service ? service.Reason : ex.Message);
    return 1;
}
