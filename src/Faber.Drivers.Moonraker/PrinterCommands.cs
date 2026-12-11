using Faber.Sdk;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber.Drivers.Moonraker;

[Command("printer")]
internal sealed partial class PrinterCommands
{
    [Command("register")]
    internal sealed partial class RegisterCommands(IPrinterCommandHost commandHost)
    {
        /// <summary>在本机登记 Moonraker 打印机。可通过 FABER_MOONRAKER_API_KEY 或 --prompt 提供凭据。</summary>
        /// <param name="printername">要登记的打印机别名。</param>
        /// <param name="host">主机名、IP 或 HTTP(S) 根地址，可指定端口。</param>
        /// <param name="prompt">在终端隐藏输入 API Key。</param>
        [Command("moonraker"), CommandFilter<PrinterNameFilter>]
        public async Task Moonraker(string printername, string host, CancellationToken cancellationToken, bool prompt = false)
        {
            try
            {
                await commandHost.RegisterAsync(MoonrakerDriver.DriverKey, printername,
                    new(host), prompt, cancellationToken);
            }
            catch (PluginServiceException ex)
            {
                throw new CommandExitException(1, ex.Reason);
            }
        }
    }
}
