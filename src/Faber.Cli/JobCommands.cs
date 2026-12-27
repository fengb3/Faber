using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Registry;
using Faber.Sdk;
using SuperCli;
using SuperCli.Attributes;

namespace Faber;

internal sealed record SendReceipt(bool? Success, string JobId, string? DeviceTaskId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartOutcome { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? LocalErrors { get; init; }
}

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
        var attempt = new Submission();
        Exception? failure = null;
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
                await session.RunAsync(printer, (bound, ct) => SubmitAsync(printer, bound, print, settings, attempt, ct),
                    attempt.RecordCleanupFailure, cancellationToken);
            }
            finally { spool.Delete(recursive: true); }
        }
        catch (Exception ex)
        {
            failure = ex;
            // Disposing the temporary copy or submission lock can also fail after the session ends.
            if (ex is not OperationCanceledException) attempt.RecordCleanupFailure();
        }

        bool failed = failure is not null || attempt.LocalErrors.Count > 0;
        var receipt = new SendReceipt(attempt.Success, attempt.JobId, attempt.DeviceTaskId)
        {
            StartOutcome = print && failed ? attempt.StartOutcome : null,
            LocalErrors = attempt.LocalErrors.Count > 0 ? [.. attempt.LocalErrors] : null,
        };
        Write(JsonSerializer.Serialize(receipt, JobJson.Default.SendReceipt));
        if (!failed) return 0;
        await Console.Error.WriteLineAsync(attempt.DescribeFailure(print, failure));
        return cancellationToken.IsCancellationRequested ? 130 : 1;
    }

    private sealed class Submission
    {
        internal string JobId { get; } = PrinterRegistry.NewJobId();
        internal bool? Success { get; set; } = false;
        internal bool Stored { get; set; }
        internal string? DeviceTaskId { get; set; }
        internal string StartOutcome { get; set; } = "notSent";
        internal HashSet<string> LocalErrors { get; } = new(StringComparer.Ordinal);

        internal void RecordCleanupFailure()
        {
            if (StartOutcome == "accepted") LocalErrors.Add("cleanup");
        }

        internal string DescribeFailure(bool print, Exception? failure)
        {
            string canceled = failure is OperationCanceledException ? "已取消等待。" : string.Empty;
            string detail = canceled.Length > 0 ? canceled : failure?.Message ?? string.Empty;
            if (!print) return detail;
            const string verify = "请核对原设备的任务状态，勿重发开打请求。";
            string stage = Stored ? "文件已存储。" : string.Empty;
            return stage + (StartOutcome switch
            {
                "accepted" => "设备已受理开打请求。"
                    + (LocalErrors.Contains("association") ? "本地任务关联保存失败，请检查打印机登记和写入权限。" : string.Empty)
                    + (LocalErrors.Contains("cleanup") ? "本地资源清理失败。" : string.Empty)
                    + canceled + verify,
                "unknown" => "开打结果未知。" + canceled + verify,
                "rejected" => "设备拒绝开打请求。" + detail,
                _ => "开打请求未发送。" + detail,
            });
        }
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
        if (jobs is null)
        {
            attempt.Success = true;
            return 0;
        }

        // Once inside StartAsync, only a driver receipt can establish that nothing was sent.
        ct.ThrowIfCancellationRequested();
        attempt.StartOutcome = "unknown";
        var result = await jobs.StartAsync(request, saved, ct);
        attempt.Success = Outcome(result);
        attempt.StartOutcome = attempt.Success.HasValue ? result.Outcome : "unknown";
        if (attempt.Success != true) throw new InvalidOperationException(bound.Current.SafeError(result.Message));
        SaveAssociation(printer, bound.Current, attempt, result);
        return 0;
    }

    private void SaveAssociation(RegisteredPrinter printer, CurrentPrinter current, Submission attempt, JobResult result)
    {
        if (result.DeviceTaskId is { } id && current.ContainsCredential(id))
            result = result with { DeviceTaskId = null };
        attempt.DeviceTaskId = result.DeviceTaskId;
        try
        {
            registry.Accept(printer, attempt.JobId, result);
        }
        catch (Exception)
        {
            // Preserve acceptance and let the session report an independent teardown failure.
            attempt.LocalErrors.Add("association");
        }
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
