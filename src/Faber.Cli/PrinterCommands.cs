using Faber.Registry;
using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;

namespace Faber;

[GlobalOptions]
internal sealed class PrinterOptions
{
    /// <summary>本机登记的打印机别名。</summary>
    [Option("--printerName")]
    public string PrinterName { get; set; } = "";

    public string RequireName() => !string.IsNullOrWhiteSpace(PrinterName)
        ? PrinterName : throw new ArgumentException("请用 --printerName 指定已登记或要新增的打印机别名。");
}

/// <summary>管理打印机的本机登记，读取局域网打印状态。</summary>
[Command("printer")]
internal partial class PrinterCommands(PrinterOptions options, PrinterRegistry registry, PrinterDrivers drivers, IOutputFormatter output)
{
    /// <summary>登记打印机。可从 FABER_BAMBU_ACCESS_CODE、FABER_MOONRAKER_API_KEY 或终端输入保存对应驱动的凭据。</summary>
    /// <param name="driver">打印机驱动。拓竹使用 bambu，Klipper 使用 moonraker。</param>
    /// <param name="via">连接方式，当前支持 lan。</param>
    /// <param name="host">内网 IP 或主机名。Moonraker 默认使用 7125 端口，也可指定端口或 HTTP(S) 根地址。</param>
    /// <param name="deviceId">拓竹打印机的机身序列号。</param>
    /// <param name="prompt">在终端隐藏输入访问码或 API Key。</param>
    /// <example>printer add --printerName bench --driver bambu --via lan --host 192.168.1.40 --device-id YOURSERIAL</example>
    /// <example>printer add --printerName klipper --driver moonraker --via lan --host 192.168.1.41</example>
    [Command("add")]
    public async Task Add(string driver, string via, string host, CancellationToken cancellationToken,
        string deviceId = "", bool prompt = false)
    {
        string name = options.RequireName();
        var input = drivers.Resolve(driver, via).AccessCodeInput;
        if (prompt && input is null)
            throw new ArgumentException("这个驱动和连接方式不支持通过 --prompt 录入访问码。");

        string? accessCode = prompt
            ? await input!.PromptForAccessCodeAsync(cancellationToken)
            : input?.ReadAccessCodeFromEnvironment();
        var printer = registry.Add(name, driver, via, host, Optional(deviceId), accessCode);
        if (input is { RequiredForStatus: true } && accessCode is null)
            Console.Error.WriteLine("打印机已登记。本次未提供访问码，可用 printer auth set --printerName <别名> 补录。");
        Write(printer);
    }

    /// <summary>列出已登记的打印机，包括当前离线的设备。</summary>
    [Command("list")]
    public void List(string driver = "") =>
        Console.WriteLine(output.Serialize(registry.List(Optional(driver)).ToArray()));

    /// <summary>查看打印机的本机登记资料。</summary>
    [Command("info")]
    [CommandFilter<NoExtraArguments>]
    public void Info() => Write(registry.Get(options.RequireName()));

    /// <summary>更改打印机在 Faber 中的别名。</summary>
    [Command("rename")]
    public void Rename(string newName) => Write(registry.Rename(options.RequireName(), newName));

    /// <summary>移除打印机的本机登记。</summary>
    [Command("remove")]
    [CommandFilter<NoExtraArguments>]
    public void Remove() => Write(registry.Remove(options.RequireName()));

    /// <summary>通过已登记的连接读取当前打印状态。</summary>
    /// <example>printer status --printerName bench --output json</example>
    [Command("status")]
    [CommandFilter<NoExtraArguments>]
    public async Task Status(CancellationToken cancellationToken)
    {
        var printer = registry.Get(options.RequireName());
        var registration = drivers.Resolve(printer.Driver, printer.Via);
        var driver = registration.Driver;
        var data = await driver.ReadStatusAsync(new PrinterConnection(printer.Host, printer.DeviceId),
            () => registration.ReadCredential(registry.GetSavedAccessCode(printer)), cancellationToken);
        var status = new PrinterStatus(printer.Name, driver.Via, data.ObservedAt.ToString("O"), data.State,
            data.JobName, data.ProgressPercent, data.Layer, data.TotalLayers, data.RemainingMinutes,
            data.NozzleCelsius, data.BedCelsius);
        Console.WriteLine(output.Serialize(status));
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private void Write(RegisteredPrinter printer) => Console.WriteLine(output.Serialize(printer));

    /// <summary>管理单台打印机的访问码或 API Key。</summary>
    [Command("auth")]
    internal partial class AuthCommands(PrinterOptions options, PrinterRegistry registry, PrinterDrivers drivers, IOutputFormatter output)
    {
        /// <summary>补录或更新凭据。从驱动对应的 FABER_BAMBU_ACCESS_CODE 或 FABER_MOONRAKER_API_KEY 读取，也可在交互终端隐藏输入。</summary>
        [Command("set")]
        [CommandFilter<NoExtraArguments>]
        public async Task Set(CancellationToken cancellationToken)
        {
            var printer = registry.Get(options.RequireName());
            if (drivers.Resolve(printer.Driver, printer.Via).AccessCodeInput is not { } input)
                throw new InvalidOperationException("这个驱动和连接方式不支持通过本命令保存访问码。");
            string code = input.ReadAccessCodeFromEnvironment() ?? await input.PromptForAccessCodeAsync(cancellationToken);
            Console.WriteLine(output.Serialize(registry.SetAccessCode(printer, code)));
        }
    }

    /// <summary>管理已登记设备的连接参数。</summary>
    [Command("connection")]
    internal partial class ConnectionCommands(PrinterOptions options, PrinterRegistry registry, IOutputFormatter output)
    {
        /// <summary>更新 LAN 地址，可同时补充或修改机身序列号。</summary>
        /// <example>printer connection set --printerName bench --via lan --host 192.168.1.41</example>
        [Command("set")]
        public void Set(string via, string host, string deviceId = "") =>
            Console.WriteLine(output.Serialize(registry.SetConnection(options.RequireName(), via, host, Optional(deviceId))));
    }
}

// SuperCli 0.1.4 skips its argument parser for commands with no local options.
internal sealed class NoExtraArguments : ICommandFilter
{
    public Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
    {
        if (context.Arguments.Length > context.CommandDepth)
            throw new ArgumentException($"命令 {context.CommandName} 包含多余参数。请使用 --help 查看用法。");
        return next(context);
    }
}

[Output]
internal sealed record PrinterStatus(string PrinterName, string Source, string ObservedAt, string? State,
    string? JobName, int? ProgressPercent, int? Layer, int? TotalLayers, int? RemainingMinutes,
    double? NozzleCelsius, double? BedCelsius);
