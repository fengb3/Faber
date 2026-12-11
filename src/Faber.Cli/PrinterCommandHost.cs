using Faber.Registry;
using Faber.Sdk;
using SuperCli;

namespace Faber;

internal sealed class PrinterCommandHost(PrinterRegistry registry, PrinterDrivers drivers, CurrentPrinter current,
    IOutputFormatter output) : IPrinterCommandHost
{
    public async Task RegisterAsync(string driverKey, string printerName, PrinterConnection connection, bool prompt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (driverKey.Split('/') is not [var driver, var via])
            throw new ArgumentException("插件需要指定 driver/via 格式的驱动标识。");
        var input = drivers.Resolve(driver, via).AccessCodeInput;
        if (prompt && input is null)
            throw new ArgumentException("这个驱动不支持交互录入凭据。");

        string? credential = prompt
            ? await input!.PromptForAccessCodeAsync(cancellationToken)
            : input?.ReadAccessCodeFromEnvironment();
        cancellationToken.ThrowIfCancellationRequested();
        var printer = registry.Add(printerName, driver, via, connection.Host, connection.DeviceId, credential);
        if (input is { RequiredForStatus: true } && credential is null)
            await Console.Error.WriteLineAsync("打印机已注册。本次未提供凭据，可用 printer auth set --printerName <别名> 补录。");
        Console.WriteLine(output.Serialize(printer));
    }

    public void SelectPrinter(string driverKey, string printerName) => current.Bind(registry.Get(printerName), driverKey);
}
