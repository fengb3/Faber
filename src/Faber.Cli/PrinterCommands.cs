using Faber.Lan;
using Faber.Registry;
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

/// <summary>管理打印机的本机登记，读取拓竹局域网状态。</summary>
[Command("printer")]
internal partial class PrinterCommands(PrinterOptions options, PrinterRegistry registry, IOutputFormatter output)
{
    /// <summary>登记打印机，将环境变量 FABER_BAMBU_ACCESS_CODE 或终端输入的访问码保存到本机的 credentials.json。</summary>
    /// <param name="driver">打印机驱动，当前支持 bambu。</param>
    /// <param name="via">连接方式，当前支持 lan。</param>
    /// <param name="host">打印机的内网 IP 或主机名。</param>
    /// <param name="deviceId">打印机的机身序列号。</param>
    /// <param name="prompt">在终端隐藏输入这台打印机的访问码。</param>
    /// <example>printer add --printerName bench --driver bambu --via lan --host 192.168.1.40 --device-id YOURSERIAL</example>
    [Command("add")]
    public async Task Add(string driver, string via, string host, CancellationToken cancellationToken,
        string deviceId = "", bool prompt = false)
    {
        string name = options.RequireName();
        string? accessCode = prompt ? await LanAccessCode.PromptAsync(cancellationToken) : LanAccessCode.FromEnvironment();
        var printer = registry.Add(name, driver, via, host, Optional(deviceId), accessCode);
        if (accessCode is null)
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

    /// <summary>通过拓竹 LAN 读取当前打印状态。</summary>
    /// <example>printer status --printerName bench --output json</example>
    [Command("status")]
    [CommandFilter<NoExtraArguments>]
    public async Task Status(CancellationToken cancellationToken)
    {
        var printer = registry.Get(options.RequireName());
        if (printer.DeviceId is null)
            throw new InvalidOperationException("读取状态需要机身序列号。请使用 printer connection set 并提供 --device-id。");

        string accessCode = LanAccessCode.ForStatus(registry, printer);
        var data = await BambuLanReader.ReadAsync(printer.Host, printer.DeviceId, accessCode, cancellationToken);
        var status = new PrinterStatus(printer.Name, "lan", data.ObservedAt.ToString("O"), data.State,
            data.JobName, data.ProgressPercent, data.Layer, data.TotalLayers, data.RemainingMinutes,
            data.NozzleCelsius, data.BedCelsius);
        Console.WriteLine(output.Serialize(status));
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private void Write(RegisteredPrinter printer) => Console.WriteLine(output.Serialize(printer));

    /// <summary>管理单台打印机的 LAN 访问码。</summary>
    [Command("auth")]
    internal partial class AuthCommands(PrinterOptions options, PrinterRegistry registry, IOutputFormatter output)
    {
        /// <summary>补录或更新访问码。从 FABER_BAMBU_ACCESS_CODE 读取，或在交互终端隐藏输入。</summary>
        [Command("set")]
        [CommandFilter<NoExtraArguments>]
        public async Task Set(CancellationToken cancellationToken)
        {
            var printer = registry.Get(options.RequireName());
            string code = LanAccessCode.FromEnvironment() ?? await LanAccessCode.PromptAsync(cancellationToken);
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
