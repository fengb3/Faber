using Faber.Sdk;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace SuperCli;

[Command("printer")]
internal sealed partial class PrinterCommands
{
    [Command("register")]
    internal sealed partial class RegisterCommands(IPrinterCommandHost commandHost)
    {
        /// <summary>在本机登记测试打印机。</summary>
        /// <param name="printername">要登记的打印机别名。</param>
        /// <param name="host">测试设备的主机名。</param>
        [Command("fixture")]
        public async Task Fixture(string printername, string host, CancellationToken cancellationToken)
        {
            try
            {
                await commandHost.RegisterAsync("fixture/lan", printername,
                    new(host), false, cancellationToken);
            }
            catch (PluginServiceException ex)
            {
                throw new CommandExitException(1, ex.Reason);
            }
        }
    }
}
