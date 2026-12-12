using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;
using SuperCli.Plugins;
using Faber.Registry;
using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;

namespace Faber;

/// <summary>管理打印机的本机登记，读取局域网打印状态。</summary>
[Command("printer")]
internal partial class PrinterCommands(PrinterRegistry registry, IOutputFormatter output,
    Func<PluginServiceScope> createScope)
{
    /// <summary>列出已登记的打印机，包括当前离线的设备。</summary>
    /// <param name="driver">按驱动名筛选，省略时列出全部登记。</param>
    [Command("list")]
    public void List(string driver = "") =>
        Console.WriteLine(output.Serialize(registry.List(Optional(driver)).ToArray()));

    /// <summary>查看打印机的本机登记资料。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    [Command("info"), CommandFilter<PrinterNameFilter>]
    public void Info(string printername) => Write(registry.Get(printername));

    /// <summary>更改打印机在 Faber 中的别名。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    /// <param name="newName">新的打印机别名。</param>
    [Command("rename"), CommandFilter<PrinterNameFilter>]
    public void Rename(string printername, string newName) => Write(registry.Rename(printername, newName));

    /// <summary>移除打印机的本机登记及已保存的凭据。</summary>
    /// <param name="printername">要移除的打印机别名。</param>
    [Command("remove"), CommandFilter<PrinterNameFilter>]
    public void Remove(string printername) => Write(registry.Remove(printername));

    /// <summary>通过已登记的连接读取当前打印状态。</summary>
    /// <param name="printername">已登记的打印机别名，省略时查询全部登记。</param>
    /// <example>printer status --printerName bench --output json</example>
    [Command("status")]
    public async Task<int> Status(CancellationToken cancellationToken, string? printername = null)
    {
        if (printername is not null)
        {
            var printer = registry.Get(printername);
            var observation = await Read(printer, ["status"], cancellationToken);
            Console.WriteLine(output.Serialize(ObservationOutput.Status(printer, observation)));
            return 0;
        }

        var items = new List<FleetItem>();
        foreach (var printer in registry.List())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var observation = await Read(printer, ["status"], cancellationToken);
                items.Add(new(printer.Name, ObservationOutput.Status(printer, observation), null));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                or TimeoutException or PluginServiceException or System.Text.Json.JsonException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                items.Add(new(printer.Name, null, new(ex is MissingPrinterDriverException ? "driver_unavailable" : "query_failed",
                    ex is PluginServiceException service ? service.Reason : ex.Message)));
            }
        }
        ObservationOutput.Fleet(items, output);
        return items.Any(i => i.Error is not null) ? 1 : 0;
    }

    /// <summary>列出当前打印机可查询的范围，或读取一个指定范围的详情。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    /// <param name="section">只查询指定范围。省略时列出当前打印机可查询的范围。</param>
    [Command("inspect"), CommandFilter<PrinterNameFilter>]
    public async Task Inspect(string printername, CancellationToken cancellationToken, string section = "")
    {
        var printer = registry.Get(printername);
        if (section.Length == 0)
        {
            var discovery = await Read(printer, [], cancellationToken);
            ObservationOutput.Discover(discovery, output);
        }
        else
        {
            var observation = await Read(printer, [section], cancellationToken);
            ObservationOutput.Inspect(observation, output);
        }
    }

    private async Task<PrinterObservation> Read(RegisteredPrinter printer, string[] sections, CancellationToken token)
    {
        var scope = createScope();
        Task<PrinterObservation> read;
        bool cleanupFailed = false;
        try
        {
            read = ReadFromScope(scope.ServiceProvider, printer, sections, token);
            // Finish the read before disposal. Propagate its result after checking cancellation and cleanup.
            await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            try
            {
                await scope.DisposeAsync();
            }
            catch (Exception)
            {
                // Teardown diagnostics may contain private driver state.
                cleanupFailed = true;
            }
        }

        token.ThrowIfCancellationRequested();
        if (cleanupFailed) throw new InvalidOperationException("打印机驱动清理资源失败，请稍后重试。");
        return await read;
    }

    private static async Task<PrinterObservation> ReadFromScope(IServiceProvider provider, RegisteredPrinter printer,
        string[] sections, CancellationToken token)
    {
        using var call = PluginApplicationSession.EnterLocalCommand(provider);
        var current = provider.GetRequiredService<CurrentPrinter>();
        current.Bind(printer);
        var registration = provider.GetRequiredService<PrinterDrivers>().Resolve(printer.Driver, printer.Via);
        try
        {
            var observation = await registration.Driver.ReadAsync(new(sections), token);
            token.ThrowIfCancellationRequested();
            ObservationValidation.Check(observation, sections);
            return observation;
        }
        catch (PluginServiceException ex)
        {
            throw new InvalidOperationException(current.SafeError(ex.Reason), ex);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new IOException("驱动提前结束了读取，请检查打印机连接或稍后重试。", ex);
        }
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private void Write(RegisteredPrinter printer) => Console.WriteLine(output.Serialize(printer));

    /// <summary>管理已登记打印机的凭据。</summary>
    [Command("auth")]
    internal partial class AuthCommands(PrinterRegistry registry, PrinterDrivers drivers, IOutputFormatter output)
    {
        /// <summary>为已登记的打印机保存凭据。优先读取其驱动指定的环境变量，也可在终端隐藏输入。</summary>
        /// <param name="printername">需要更新凭据的打印机别名。</param>
        [Command("set"), CommandFilter<PrinterNameFilter>]
        public async Task Set(string printername, CancellationToken cancellationToken)
        {
            var printer = registry.Get(printername);
            if (drivers.Resolve(printer.Driver, printer.Via).AccessCodeInput is not { } input)
                throw new InvalidOperationException("这个驱动和连接方式不支持保存凭据。");
            string code = input.ReadAccessCodeFromEnvironment() ?? await input.PromptForAccessCodeAsync(cancellationToken);
            Console.WriteLine(output.Serialize(registry.SetAccessCode(printer, code)));
        }
    }

    /// <summary>管理已登记设备的连接参数。</summary>
    [Command("connection")]
    internal partial class ConnectionCommands(PrinterRegistry registry, IOutputFormatter output)
    {
        /// <summary>更新打印机的连接设置。</summary>
        /// <param name="printername">已登记的打印机别名。</param>
        /// <param name="via">驱动支持的连接方式。</param>
        /// <param name="host">驱动支持的打印机地址。</param>
        /// <param name="deviceId">驱动使用的设备标识，省略时保留已有值。</param>
        /// <example>printer connection set --printerName bench --via lan --host 192.168.1.41</example>
        [Command("set"), CommandFilter<PrinterNameFilter>]
        public void Set(string printername, string via, string host, string deviceId = "") =>
            Console.WriteLine(output.Serialize(registry.SetConnection(printername, via, host, Optional(deviceId))));
    }
}

[Output]
internal sealed record PrinterStatus(string PrinterName, string Source, string ObservedAt, string? State,
    string? JobName, int? ProgressPercent, int? Layer, int? TotalLayers, int? RemainingMinutes,
    double? NozzleCelsius, double? BedCelsius);
