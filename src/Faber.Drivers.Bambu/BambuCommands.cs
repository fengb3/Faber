using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber.Drivers.Bambu;

[Command("bambu")]
internal partial class BambuCommands
{
    [Command("ams")]
    internal partial class AmsCommands(BambuLanDriver driver, IPrinterCommandHost host, IOutputFormatter output)
    {
        /// <summary>列出当前拓竹打印机报告的 AMS 和槽位。</summary>
        /// <param name="printername">已登记的拓竹打印机别名。</param>
        [Command("list"), CommandFilter<PrinterNameFilter>]
        public async Task List(string printername, CancellationToken cancellationToken)
        {
            try
            {
                host.SelectPrinter(BambuLanDriver.DriverKey, printername);
                var result = await driver.ListAmsAsync(cancellationToken);
                Console.WriteLine(output.Serialize(result));
                if (output.Format == "markdown" && result.Units.Any(unit => unit.Slots.Any(slot =>
                    slot.Occupied is null || slot.Material is null)))
                    Console.WriteLine("槽位表中的空白表示打印机未提供该值。");
            }
            catch (PluginServiceException ex)
            {
                // GetTarget and ReadCredential return user-facing errors through the host proxy.
                throw new CommandExitException(1, ex.Reason);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or TimeoutException)
            {
                throw new CommandExitException(1, ex.Message);
            }
        }
    }
}

[Output]
internal sealed record AmsList(string Coverage, AmsUnit[] Units);
[Output]
internal sealed record AmsUnit(string Id, AmsSlot[] Slots);
[Output]
internal sealed record AmsSlot(string Id, bool? Occupied, string? Material);
