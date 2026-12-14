using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Faber.Tests;

public sealed class JobServiceTests
{
    [Fact]
    public async Task UploadOnlyDriverCanBeResolvedWithoutControlOrObjects()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IPrinterStorageDriver, UploadOnly>("sim/lan");
        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredKeyedService<IPrinterStorageDriver>("sim/lan");
        Assert.Equal("disk", (await storage.GetStorageAsync(CancellationToken.None)).Recommended);
        Assert.Null(provider.GetKeyedService<IPrinterJobDriver>("sim/lan"));
        Assert.Null(provider.GetKeyedService<IPrinterJobObjectDriver>("sim/lan"));
    }

    [Fact]
    public void StaleAndTemporarilyLockedDefaultsAreRecheckedAfterMerging()
    {
        var range = new PrintOption(new("level", "integer", true, Minimum: 2, Maximum: 6, Step: 2), "2");
        var mode = new PrintOption(new("mode", "enum", true, Values: ["a", "b"]), "a");
        var saved = new JobSetting[] { new("level", "4"), new("mode", "b") };
        var values = JobCommands.ResolveOptions([range, mode], saved, [new("level", "6")]);
        Assert.Contains(new JobSetting("mode", "b"), values);
        Assert.Contains(new JobSetting("level", "6"), values);
        Assert.Throws<InvalidOperationException>(() => JobCommands.ResolveOptions([range], saved, []));
        var locked = mode with { Descriptor = mode.Descriptor with { Available = false, Reason = "模拟设备忙" } };
        Assert.Contains("模拟设备忙", Assert.Throws<InvalidOperationException>(() => JobCommands.ResolveOptions([range, locked], saved, [])).Message);
        Assert.Throws<ArgumentException>(() => JobCommands.ResolveOptions([range, mode], saved, [new("level", "3")]));
    }

    private sealed class UploadOnly : IPrinterStorageDriver
    {
        public Task<PrinterStorage> GetStorageAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new PrinterStorage("disk", [new("disk", "模拟存储", true, [".3mf"], [], null)]));

        public Task<StoredPrintFile> StoreAsync(StorageRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new StoredPrintFile(request.Name, false));
    }
}
