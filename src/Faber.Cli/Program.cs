using Faber;
using Faber.Registry;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;
using SuperCli.Exceptions;

[assembly: CliDescription("登记本机的 3D 打印机，查询状态并控制支持的部件。")]

try
{
    // StreamWriter defaults to UTF-8 without a BOM. Leave attached terminals on their own code page.
    if (Console.IsOutputRedirected)
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
    if (Console.IsErrorRedirected)
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    args = PrinterApplication.PrepareArguments(args);

    var builder = CliApplication.CreateBuilder();
    if (Console.IsOutputRedirected)
        builder.Services.AddSingleton<Func<TextWriter>>(WatchOutput.Open);
    // Local service administration must remain available even if a plugin has since broken.
    var route = PluginCommands.WithoutOutputOption(args);
    bool management = route is ["plugin", ..]
        or ["serve", "status" or "stop" or "restart", ..];
    using var pluginLease = management ? null : PluginStore.OpenReadLease();
    var catalog = management ? new DriverCatalog(new HashSet<string>(StringComparer.Ordinal))
        : DriverCatalog.Load(builder, pluginLease is not null);
    if (catalog.ShowRegistrationHelp(route))
        return 0;
    builder.Services.AddSingleton(catalog);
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
                              or UnauthorizedAccessException or TimeoutException or PluginServiceException or PluginConfigurationException
                              or System.Text.Json.JsonException or PluginInstallException)
{
    await Console.Error.WriteLineAsync(ex is PluginServiceException service ? service.Reason : ex.Message);
    return 1;
}
