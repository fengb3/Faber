using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<ICurrentPrinter>();
        services.ImportService<IPrinterCommandHost>();
        services.ExportScoped<IPrinterDriver>(sp => new StatusDriver(sp.GetRequiredService<ICurrentPrinter>()), key: "fixture/lan");
    }
}

internal sealed class StatusDriver(ICurrentPrinter current) : IPrinterDriver
{
    public CredentialInput? CredentialInput => new("FABER_FIXTURE_KEY", "测试凭据", "测试凭据不能为空。", null);
    public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);

    public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = current.GetTarget("fixture/lan");
        if (target.Connection.Host == "timeout.local")
            throw new OperationCanceledException("模拟驱动内部超时。");
        if (target.Connection.Host == "leak.local")
            throw new IOException($"示例错误，认证字段 {current.ReadCredential("fixture/lan")}");
        if (target.Connection.Host == "malformed.local")
            return Task.FromResult(new PrinterObservation(DateTimeOffset.UnixEpoch.ToString("O"),
                [new("status", "complete")], [null!], []));
        var snapshot = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O"));
        foreach (var section in request.Sections)
        {
            if (section == "status")
            {
                snapshot.Root.Add(FaberComponents.PrintStatus, new PrintStatus("IDLE", target.Connection.Host,
                    null, null, null, null, null, null));
            }
            else if (section == "fixture.channel")
            {
                snapshot.Root.Add("fixture.vendor", 17, new Temperature(33.5), ComponentJson.Default.Temperature);
            }
            else
            {
                snapshot.SetCoverage(section, "unsupported");
                continue;
            }
            snapshot.SetCoverage(section, "complete");
        }
        return Task.FromResult(snapshot.Build());
    }
}
