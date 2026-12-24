using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Faber;

internal sealed class MissingPrinterDriverException(string message) : ArgumentException(message);

internal sealed record PrinterDriverRegistration(string Id, string Via, IPrinterDriver Driver)
{
    public PrinterAccessCodeInput? AccessCodeInput => Driver.CredentialInput is { } c ? new(c.EnvironmentVariable,
        c.Prompt, c.EmptyInputMessage, c.MissingForStatusMessage) : null;

    public ConnectionCheck InspectConnection(PrinterConnection connection) => Driver.CheckConnection(connection)
        ?? throw new InvalidOperationException("驱动没有返回连接校验结果。");

    public ConnectionCheck Check(PrinterConnection connection)
    {
        var check = InspectConnection(connection);
        if (check.Error is not null) throw new ArgumentException(check.Error);
        return check;
    }
}

internal sealed class PrinterDrivers(IServiceProvider services, DriverCatalog catalog)
{
    internal static string Key(string driver, string via) => $"{driver.ToLowerInvariant()}/{via.ToLowerInvariant()}";

    public PrinterDriverRegistration Resolve(string id, string via)
    {
        string key = Key(id, via);
        if (!catalog.Keys.Contains(key) || id.Contains('/') || via.Contains('/'))
            throw new MissingPrinterDriverException($"未安装打印机驱动 {key}。配置可信清单后，运行 faber plugin search --driver {key}，再用 faber plugin install 安装返回的插件。");
        return new(id.ToLowerInvariant(), via.ToLowerInvariant(), services.GetRequiredKeyedService<IPrinterDriver>(key));
    }
}
