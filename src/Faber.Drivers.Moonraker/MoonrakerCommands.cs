using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber.Drivers.Moonraker;

[Command("moonraker")]
internal sealed partial class MoonrakerCommands(MoonrakerDriver client, IPrinterCommandHost host, IOutputFormatter output)
{
    /// <summary>查询当前打印机的 Moonraker 版本和 Klipper 连接状态。</summary>
    /// <param name="printername">已登记的 Moonraker 打印机别名。</param>
    [Command("server-info"), CommandFilter<PrinterNameFilter>]
    public async Task ServerInfo(string printername, CancellationToken cancellationToken)
    {
        try
        {
            host.SelectPrinter(MoonrakerDriver.DriverKey, printername);
            var info = await client.ReadServerInfoAsync(cancellationToken);
            Console.WriteLine(output.Serialize(info));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or TimeoutException or PluginServiceException)
        {
            throw new CommandExitException(1, ex is PluginServiceException service ? service.Reason : ex.Message);
        }
    }
}

[Output]
public sealed record MoonrakerServerInfo(bool? KlippyConnected, string? KlippyState, string? MoonrakerVersion, string? ApiVersion);
