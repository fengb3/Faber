using System.Text.Json;
using System.Text.Json.Serialization;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber.Drivers.Bambu;

[Command("bambu")]
internal partial class BambuCommands
{
    [Command("ams")]
    internal partial class AmsCommands(BambuLanDriver driver)
    {
        /// <summary>列出当前拓竹打印机报告的 AMS 和槽位。</summary>
        [Command("list")]
        public async Task List(CancellationToken cancellationToken)
        {
            try
            {
                var result = await driver.ListAmsAsync(cancellationToken);
                Console.WriteLine(JsonSerializer.Serialize(result, BambuJson.Default.AmsList));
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

internal sealed record AmsList(string Coverage, AmsUnit[] Units);
internal sealed record AmsUnit(string Id, AmsSlot[] Slots);
internal sealed record AmsSlot(string Id, bool? Occupied, string? Material);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(AmsList))]
internal partial class BambuJson : JsonSerializerContext;
