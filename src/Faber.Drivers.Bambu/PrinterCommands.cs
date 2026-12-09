using Faber.Sdk;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber.Drivers.Bambu;

[Command("printer")]
internal partial class PrinterCommands
{
    [Command("register")]
    internal partial class RegisterCommands(IPrinterCommandHost commandHost)
    {
        /// <summary>在本机登记拓竹 LAN 打印机。可通过 FABER_BAMBU_ACCESS_CODE 或 --prompt 提供凭据。</summary>
        /// <param name="printername">要登记的打印机别名。</param>
        /// <param name="host">打印机的内网 IP 或主机名。</param>
        /// <param name="deviceId">拓竹打印机的机身序列号。</param>
        /// <param name="prompt">在终端隐藏输入访问码。</param>
        [Command("bambu"), CommandFilter<PrinterNameFilter>]
        public async Task Bambu(string printername, string host, CancellationToken cancellationToken,
            string deviceId = "", bool prompt = false)
        {
            try
            {
                await commandHost.RegisterAsync(BambuLanDriver.DriverKey, printername,
                    new(host, deviceId.Length == 0 ? null : deviceId), prompt, cancellationToken);
            }
            catch (PluginServiceException ex)
            {
                throw new CommandExitException(1, ex.Reason);
            }
        }
    }
}
