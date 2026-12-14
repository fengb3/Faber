using Faber.Sdk;

namespace SuperCli;

// No device I/O. The separately packaged native plugin exercises the same ABI as third-party drivers.
internal sealed class JobDriver(ICurrentPrinter current) : IPrinterStorageDriver, IPrinterJobDriver
{
    private bool First => current.GetTarget("fixture/lan").Connection.Host == "first.local";

    public Task<PrinterStorage> GetStorageAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PrinterStorage("disk", [
            new("disk", "模拟磁盘", true, [".sim"], [".sim"], null),
            new("card", "模拟卡", First, [".sim"], [".sim"], First ? null : "未插入"),
        ]));

    public Task<StoredPrintFile> StoreAsync(StorageRequest request, CancellationToken cancellationToken)
    {
        if (File.ReadAllText(request.Source) != "simulated slice") throw new IOException("测试文件内容不匹配。");
        return Task.FromResult(new StoredPrintFile(string.Join('/', request.Storage, request.Name), false));
    }

    public Task<PrintOption[]> GetOptionsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<PrintOption[]>(First ?
            [new(new("speed", "integer", true, Minimum: 1, Maximum: 5), "2"), new(new("mode", "enum", true, Values: ["a", "b"]), "a")] :
            [new(new("quality", "enum", true, Values: ["fine"]), "fine")]);

    public Task ValidateAsync(PrintRequest request, CancellationToken cancellationToken)
    {
        if (request.Plate != 2 || request.Filaments is not [{ Name: "1", Value: "slot-a" }, { Name: "2", Value: "slot-b" }])
            throw new InvalidOperationException("模拟打印要求第 2 盘和两个独立映射。");
        return Task.CompletedTask;
    }

    public async Task<JobResult> StartAsync(PrintRequest request, StoredPrintFile stored, CancellationToken cancellationToken)
    {
        await ValidateAsync(request, cancellationToken);
        var options = request.Options.ToDictionary(o => o.Name, o => o.Value, StringComparer.Ordinal);
        bool ready = First ? stored.Path == "card/parts.sim" && options["speed"] == "4" && options["mode"] == "b"
            : stored.Path == "disk/parts.sim" && options["quality"] == "fine";
        return ready ? new("accepted", "模拟驱动接受开打。", "701") : new("rejected", "模拟设备拒绝开打。");
    }

    public Task<JobResult> ControlAsync(string action, CancellationToken cancellationToken) =>
        Task.FromResult(new JobResult("notSent", "没有正在打印的任务，操作不了"));
}
