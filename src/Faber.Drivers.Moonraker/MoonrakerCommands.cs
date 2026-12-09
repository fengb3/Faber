using System.Text.Json;
using System.Text.Json.Serialization;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber.Drivers.Moonraker;

[Command("moonraker")]
internal partial class MoonrakerCommands(MoonrakerDriver client)
{
    /// <summary>查询当前打印机的 Moonraker 版本和 Klipper 连接状态。</summary>
    [Command("server-info")]
    public async Task ServerInfo(CancellationToken cancellationToken)
    {
        try
        {
            var info = await client.ReadServerInfoAsync(cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(info, MoonrakerJson.Default.MoonrakerServerInfo));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or TimeoutException or PluginServiceException)
        {
            throw new CommandExitException(1, ex is PluginServiceException service ? service.Reason : ex.Message);
        }
    }
}

public sealed record MoonrakerServerInfo(bool? KlippyConnected, string? KlippyState, string? MoonrakerVersion, string? ApiVersion);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(MoonrakerServerInfo))]
internal partial class MoonrakerJson : JsonSerializerContext;
