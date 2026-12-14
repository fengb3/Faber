using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Registry;
using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;

namespace Faber;

internal sealed record SendReceipt(bool? Success, string JobId, string? DeviceTaskId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SendReceipt))]
[JsonSerializable(typeof(JobResult))]
[JsonSerializable(typeof(PrinterStorage))]
[JsonSerializable(typeof(PrintOption[]))]
[JsonSerializable(typeof(CurrentPlate))]
[JsonSerializable(typeof(JobDefaults))]
internal sealed partial class JobJson : JsonSerializerContext;

/// <summary>发送文件并操作所选打印机的当前任务。</summary>
[Command("job")]
internal partial class JobCommands(PrinterRegistry registry, PrinterSession session, IOutputFormatter output)
{
    /// <summary>发送文件。指定 --print 时按所选盘和显式耗材映射开打。</summary>
    /// <param name="printername">已登记的打印机别名。</param>
    /// <param name="file">本地模型或切片文件。</param>
    /// <param name="storage">存储目标 ID。</param>
    /// <param name="print">上传后开打。</param>
    /// <param name="plate">多盘文件的盘号。</param>
    /// <param name="filament">切片耗材编号=完整料槽 ID，可重复。</param>
    /// <param name="option">驱动选项名=值，可重复。</param>
    /// <param name="allowColorMismatch">本次允许已知颜色不同。</param>
    [Command("send"), CommandFilter<JobArgumentFilter>]
    public async Task<int> Send(string printername, string file, CancellationToken cancellationToken,
        string? storage = null, bool print = false, string? plate = null, string? filament = null,
        string? option = null, bool allowColorMismatch = false)
    {
        string jobId = PrinterRegistry.NewJobId();
        var attempt = new Submission(jobId);
        try
        {
            var printer = registry.Get(printername);
            if (!print && (plate is not null || filament is not null || option is not null || allowColorMismatch))
                throw new ArgumentException("指定选盘、耗材或打印选项时需要 --print。");
            int? plateNumber = plate is null ? null : Positive(plate);
            using var submission = registry.LockSubmission(printer);
            var spool = Directory.CreateTempSubdirectory("faber-send-");
            try
            {
                string name = Path.GetFileName(Path.GetFullPath(file));
                string source = Path.Combine(spool.FullName, name);
                using (var input = File.OpenRead(file))
                using (var copy = File.Create(source))
                    await input.CopyToAsync(copy, cancellationToken);

                var settings = new PrintRequest(new(storage ?? printer.Defaults?.Storage ?? string.Empty, source, name), plateNumber,
                    JobArgumentFilter.Settings(filament), allowColorMismatch, JobArgumentFilter.Settings(option));
                await session.RunAsync(printer, (bound, ct) => SubmitAsync(printer, bound, print, settings, attempt, ct), cancellationToken);
            }
            finally { spool.Delete(recursive: true); }
            return 0;
        }
        catch (Exception ex)
        {
            string stage = attempt.Stored && print ? "文件已存储。" : string.Empty;
            await Console.Error.WriteLineAsync(stage + (ex is OperationCanceledException ? "已取消等待。" : ex.Message));
            return cancellationToken.IsCancellationRequested ? 130 : 1;
        }
        finally
        {
            Write(JsonSerializer.Serialize(new SendReceipt(attempt.Success, jobId, attempt.DeviceTaskId), JobJson.Default.SendReceipt));
        }
    }

    private sealed class Submission(string jobId)
    {
        internal string JobId { get; } = jobId;
        internal bool? Success { get; set; } = false;
        internal bool Stored { get; set; }
        internal string? DeviceTaskId { get; set; }
    }

    private async Task<int> SubmitAsync(RegisteredPrinter printer, BoundPrinter bound, bool print, PrintRequest settings, Submission attempt, CancellationToken ct)
    {
        var disk = bound.Storage ?? throw new InvalidOperationException("当前驱动不支持文件存储。");
        var jobs = print ? RequireJobs(bound) : null;
        var targets = await disk.GetStorageAsync(ct);
        var target = SelectTarget(targets, settings.File.Storage.Length == 0 ? null : settings.File.Storage, settings.File.Name, print);
        var upload = settings.File with { Storage = target.Id };
        var options = jobs is null ? [] : ResolveOptions(await jobs.GetOptionsAsync(ct), printer.Defaults?.Options ?? [], settings.Options);
        var request = settings with { File = upload, Options = options, SubmissionId = attempt.JobId };
        if (jobs is not null) await jobs.ValidateAsync(request, ct);
        await Console.Error.WriteLineAsync($"存储目标 {target.Id}（{target.Name}）。{target.Reason}");
        attempt.Success = null;
        var saved = await disk.StoreAsync(upload, ct);
        if (saved.Outcome != "stored" || string.IsNullOrWhiteSpace(saved.Path))
        {
            attempt.Success = saved.Outcome is "notSent" or "failed" ? false : null;
            throw new InvalidOperationException(bound.Current.SafeError(saved.Message ?? "无法核实文件存储结果。"));
        }
        attempt.Stored = true;
        await Console.Error.WriteLineAsync(bound.Current.SafeError((saved.Reused ? "已复用 " : "已存储并校验 ") + saved.Path));
        if (jobs is not null)
        {
            var result = await jobs.StartAsync(request, saved, ct);
            attempt.Success = Outcome(result);
            if (attempt.Success != true) throw new InvalidOperationException(bound.Current.SafeError(result.Message));
            attempt.DeviceTaskId = result.DeviceTaskId;
            registry.Accept(printer, attempt.JobId, result);
        }
        attempt.Success = true;
        return 0;
    }

    internal static StorageTarget SelectTarget(PrinterStorage storage, string? selected, string name, bool print)
    {
        string id = selected ?? storage.Recommended;
        var target = storage.Targets.SingleOrDefault(t => t.Id == id) ?? throw new ArgumentException($"未知存储目标 {id}。");
        bool Supports(string[] formats) => formats.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        if (!target.Available || !Supports(target.Writable) || (print && !Supports(target.Printable)))
            throw new InvalidOperationException($"存储 {id} 当前不可用或未验证此格式的操作。{target.Reason}");
        return target;
    }

    internal static JobSetting[] Merge(params JobSetting[][] layers)
    {
        Dictionary<string, JobSetting> merged = new(StringComparer.Ordinal);
        foreach (var setting in layers.SelectMany(layer => layer))
            merged[setting.Name] = setting;
        return merged.Values.ToArray();
    }

    internal static JobSetting[] ResolveOptions(PrintOption[] descriptors, JobSetting[] saved, JobSetting[] supplied)
    {
        var defaults = descriptors.Where(o => o.DefaultValue is not null && o.Descriptor.Available)
            .Select(o => new JobSetting(o.Descriptor.Name, o.DefaultValue!)).ToArray();
        var result = Merge(defaults, saved, supplied);
        foreach (var setting in result)
        {
            var descriptor = descriptors.SingleOrDefault(o => o.Descriptor.Name == setting.Name)?.Descriptor;
            if (descriptor is null || !descriptor.Available)
                throw new InvalidOperationException($"选项 {setting.Name} 未声明或不可用。{descriptor?.Reason}");
            if (!ValidValue(descriptor, setting.Value))
                throw new ArgumentException($"选项 {setting.Name} 的值 {setting.Value} 无效。");
        }
        return result;
    }

    private static bool ValidValue(ControlDescriptor descriptor, string value)
    {
        if (descriptor.Values is not null && !descriptor.Values.Contains(value, StringComparer.Ordinal)) return false;
        return descriptor.Type switch
        {
            "boolean" or "bool" => bool.TryParse(value, out _),
            "integer" or "int" => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
                && (descriptor.Minimum is null || number >= descriptor.Minimum) && (descriptor.Maximum is null || number <= descriptor.Maximum)
                && (descriptor.Step is not > 0 || ((long)number - (descriptor.Minimum ?? 0)) % descriptor.Step == 0),
            "enum" or "string" => true,
            _ => false,
        };
    }

    internal static IPrinterJobDriver RequireJobs(BoundPrinter bound) => bound.Jobs ?? throw new InvalidOperationException("当前驱动不支持打印任务操作。");
    private static IPrinterJobObjectDriver RequireObjects(BoundPrinter bound) => bound.Objects ?? throw new InvalidOperationException("当前驱动不支持查询或跳过打印件。");
    private static int Positive(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0
        ? id : throw new ArgumentException("请指定有效的正整数编号。");
    private static bool? Outcome(JobResult result) => result.Outcome switch { "accepted" => true, "rejected" or "notSent" => false, _ => null };
    private void Write(string json) => Console.WriteLine(output.Format == "markdown" ? $"\u0060\u0060\u0060json\n{json}\n\u0060\u0060\u0060" : json);

    /// <summary>暂停当前打印。</summary>
    [Command("pause"), CommandFilter<JobArgumentFilter>]
    public Task<int> Pause(string printername, CancellationToken cancellationToken) => Control(printername, "pause", null, cancellationToken);

    /// <summary>继续当前已暂停的打印。</summary>
    [Command("resume"), CommandFilter<JobArgumentFilter>]
    public Task<int> Resume(string printername, CancellationToken cancellationToken) => Control(printername, "resume", null, cancellationToken);

    /// <summary>终止当前打印。</summary>
    [Command("terminate"), CommandFilter<JobArgumentFilter>]
    public Task<int> Terminate(string printername, CancellationToken cancellationToken) => Control(printername, "terminate", null, cancellationToken);

    /// <summary>读取当前盘的打印件标识、名称和选件图。</summary>
    [Command("objects"), CommandFilter<JobArgumentFilter>]
    public async Task Objects(string printername, CancellationToken cancellationToken)
    {
        var result = await session.RunAsync(registry.Get(printername), (bound, ct) => RequireObjects(bound).GetObjectsAsync(ct), cancellationToken);
        Write(JsonSerializer.Serialize(result, JobJson.Default.CurrentPlate));
    }

    /// <summary>跳过当前盘清单中的一个打印件。</summary>
    [Command("skip"), CommandFilter<JobArgumentFilter>]
    public Task<int> Skip(string printername, string objectId, CancellationToken cancellationToken) =>
        Control(printername, "skip", Positive(objectId), cancellationToken);

    private async Task<int> Control(string printerName, string action, int? id, CancellationToken token)
    {
        JobResult? result = null;
        int exit = 0;
        try
        {
            await session.RunAsync(registry.Get(printerName), async (bound, ct) =>
            {
                var reply = id.HasValue ? await RequireObjects(bound).SkipAsync(id.Value, ct) : await RequireJobs(bound).ControlAsync(action, ct);
                result = reply with { Message = bound.Current.SafeError(reply.Message) };
                return 0;
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            exit = 130;
            await Console.Error.WriteLineAsync("已取消等待，请先核对打印机状态。");
        }
        catch (InvalidOperationException ex) when (result is not null)
        {
            exit = 1;
            await Console.Error.WriteLineAsync(ex.Message);
        }
        if (result is null) return exit;
        if (Outcome(result) == true)
        {
            Write(JsonSerializer.Serialize(result, JobJson.Default.JobResult));
            return exit;
        }
        await Console.Error.WriteLineAsync(result.Message);
        return exit == 0 ? 1 : exit;
    }

    /// <summary>查看或逐项保存本机打印默认值。--clear 清除该机原有默认值。</summary>
    [Command("defaults"), CommandFilter<JobArgumentFilter>]
    public void Defaults(string printername, string? storage = null, string? option = null, bool clear = false)
    {
        var printer = registry.Get(printername);
        if (clear || storage is not null || option is not null)
            printer = registry.SetDefaults(printer, storage, JobArgumentFilter.Settings(option), clear);
        Write(JsonSerializer.Serialize(printer.Defaults ?? new(null, []), JobJson.Default.JobDefaults));
    }
}
