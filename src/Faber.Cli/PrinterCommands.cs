using SuperCli.Exceptions;
using Faber.Registry;
using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;

namespace Faber;

/// <summary>管理打印机登记，查询状态并控制支持的部件。</summary>
[Command("printer")]
internal partial class PrinterCommands(PrinterRegistry registry, IOutputFormatter output,
    PrinterSession session, Func<TextWriter>? openWatchOutput = null)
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
            Console.WriteLine(output.Serialize(TrackedStatus(printer, observation)));
            return 0;
        }

        var items = new List<FleetItem>();
        foreach (var printer in registry.List())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var observation = await Read(printer, ["status"], cancellationToken);
                items.Add(new(printer.Name, TrackedStatus(printer, observation), null));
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
        if (section is "storage" or "print-options")
        {
            var json = await session.RunAsync(printer, async (bound, ct) => section == "storage"
                ? System.Text.Json.JsonSerializer.Serialize(await (bound.Storage ?? throw new InvalidOperationException("当前驱动不支持文件存储。")).GetStorageAsync(ct), JobJson.Default.PrinterStorage)
                : System.Text.Json.JsonSerializer.Serialize(await JobCommands.RequireJobs(bound).GetOptionsAsync(ct), JobJson.Default.PrintOptionArray), cancellationToken);
            ObservationOutput.WriteInspection(json, output);
            return;
        }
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

    /// <summary>设置一个部件属性。先用 inspect --section 查看可写属性、取值和当前限制。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    /// <param name="target">部件的完整实体 ID。</param>
    /// <param name="property">可写属性名。</param>
    /// <param name="value">要设置的值，按驱动公布的单位填写。</param>
    /// <example>printer set --printerName home --target fans/left --property speedPercent --value 30</example>
    [Command("set"), CommandFilter<PrinterControlFilter>]
    public Task<int> Set(string printername, string target, string property, string value, CancellationToken cancellationToken) =>
        ControlAsync(printername, new("set", target, property, value), cancellationToken);

    /// <summary>执行一次部件动作。先用 inspect --section 核对参数与方向，结果未知时请勿直接重试。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    /// <param name="target">部件的完整实体 ID。</param>
    /// <param name="action">动作名。</param>
    /// <param name="arg">一个参数，格式为 参数名=值。点动前请在机旁确认剩余行程。</param>
    /// <example>printer invoke --printerName home --target motion/y --action jog --arg deltaMm=-10</example>
    [Command("invoke"), CommandFilter<PrinterControlFilter>]
    public Task<int> Invoke(string printername, string target, string action, string arg, CancellationToken cancellationToken)
    {
        var parts = arg.Split('=');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
            throw new CommandExitException(1, "请用 --arg 参数名=值 指定一个动作参数。");
        return ControlAsync(printername, new("invoke", target, action, parts[1], parts[0]), cancellationToken);
    }

    private Task<int> ControlAsync(string printerName, PrinterControlRequest request, CancellationToken token) =>
        PrinterControl.RunAsync(session, registry.Get(printerName), request, output.Format == "markdown", token);

    /// <summary>持续显示打印状态、温度和设备告警的变化。按 Ctrl+C 结束。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    [Command("watch"), CommandFilter<PrinterNameFilter>]
    public Task<int> Watch(string printername, CancellationToken cancellationToken)
    {
        var printer = registry.Get(printername);
        return session.RunAsync<int>(printer, async (target, ct) =>
        {
            var writer = openWatchOutput?.Invoke() ?? Console.Out;
            await foreach (var frame in PrinterWatch.ObserveAsync(target.Driver, target.Watch, Task.Delay, ct))
            {
                var summary = ObservationOutput.OptionalSummary(frame);
                var jobId = summary is null ? null : registry.Track(printer, summary, frame.ObservedAt);
                await PrinterWatch.WriteAsync(writer, frame, output.Format == "markdown", ct, jobId);
            }
            return 0;
        }, cancellationToken);
    }

    private PrinterStatus TrackedStatus(RegisteredPrinter printer, PrinterObservation observation)
    {
        var data = ObservationOutput.Summary(observation);
        return ObservationOutput.Status(printer, observation) with { JobId = registry.Track(printer, data, observation.ObservedAt), DeviceTaskId = data.DeviceTaskId };
    }

    private Task<PrinterObservation> Read(RegisteredPrinter printer, string[] sections, CancellationToken token) =>
        session.RunAsync(printer, async (target, ct) =>
        {
            var observation = await target.Driver.ReadAsync(new(sections), ct);
            ct.ThrowIfCancellationRequested();
            ObservationValidation.Check(observation, sections);
            if (sections is ["cameras"] && !target.HasCameraStream)
                return CameraPipeline.DisableUnavailableOperations(observation);
            return observation;
        }, token);

    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private void Write(RegisteredPrinter printer) => Console.WriteLine(output.Serialize(printer));

    /// <summary>输出相机原始数据。用 printer inspect --printerName home --section cameras 查看镜头。</summary>
    [Command("camera")]
    internal partial class CameraCommands(PrinterRegistry registry, PrinterSession session, Func<CameraOutput> openOutput)
    {
        /// <summary>向标准输出写入一个 H.264 Annex B 关键帧。已移除 --save，请用管道或重定向保存。</summary>
        /// <param name="printername">已登记的打印机别名。</param>
        /// <param name="camera">完整镜头 ID，例如 cameras/4。省略时由驱动选择。</param>
        /// <example>printer camera snapshot --printerName home > frame.h264</example>
        [Command("snapshot"), CommandFilter<PrinterNameFilter>]
        public Task<int> Snapshot(string printername, CancellationToken cancellationToken, string? camera = null) =>
            RunAsync(printername, camera, false, cancellationToken);

        /// <summary>向标准输出连续写入同一镜头的 H.264 Annex B 实况。请用管道连接播放器，按 Ctrl+C 结束。</summary>
        /// <param name="printername">已登记的打印机别名。</param>
        /// <param name="camera">完整镜头 ID，例如 cameras/4。省略时由驱动选择。</param>
        /// <example>printer camera live --printerName home | ffplay -f h264 -i pipe:0</example>
        [Command("live"), CommandFilter<PrinterNameFilter>]
        public Task<int> Live(string printername, CancellationToken cancellationToken, string? camera = null) =>
            RunAsync(printername, camera, true, cancellationToken);

        private async Task<int> RunAsync(string printerName, string? camera, bool live, CancellationToken token)
        {
            if (camera is not null && !CameraFrameValidation.IsCameraId(camera))
                throw new ArgumentException("请用 --camera 指定完整镜头 ID，或省略该选项。", nameof(camera));
            using var output = openOutput();
            return await session.RunAsync(registry.Get(printerName), async (target, ct) =>
            {
                var driver = target.CameraStream ?? throw new InvalidOperationException(CameraPipeline.MissingService);
                await CameraPipeline.RunAsync(driver, camera, live, output, ct);
                return 0;
            }, token);
        }
    }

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
    double? NozzleCelsius, double? BedCelsius, string? JobId = null, string? DeviceTaskId = null);
