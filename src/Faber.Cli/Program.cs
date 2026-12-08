using Faber;
using Faber.Registry;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

[assembly: CliDescription("登记本机的 3D 打印机，通过局域网查询拓竹和 Klipper 打印状态。")]

try
{
    var builder = CliApplication.CreateBuilder();
    builder.Services.AddSingleton(PrinterDrivers.BuiltIn);
    builder.Services.AddSingleton<PrinterRegistry>();
    return await builder.Build().RunAsync(args);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("查询已取消。");
    return 130;
}
catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                              or UnauthorizedAccessException or TimeoutException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
