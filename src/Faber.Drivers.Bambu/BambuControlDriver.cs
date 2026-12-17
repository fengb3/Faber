using System.Security.Cryptography.X509Certificates;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Drivers.Bambu;

internal sealed class BambuControlDriver : IPrinterControlDriver
{
    private readonly ICurrentPrinter current;
    private readonly int port;
    private readonly X509Certificate2Collection trustedRoots;
    private readonly TimeSpan timeout;

    internal BambuControlDriver(ICurrentPrinter current) : this(current, 8883, BambuLanReader.TrustedRoots)
    {
    }

    internal BambuControlDriver(ICurrentPrinter current, int port, X509Certificate2Collection trustedRoots,
        TimeSpan? timeout = null)
    {
        this.current = current;
        this.port = port;
        this.trustedRoots = trustedRoots;
        this.timeout = timeout ?? TimeSpan.FromSeconds(20);
    }

    public async Task<PrinterControlResult> ExecuteAsync(PrinterControlRequest request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        (string Host, string DeviceId, string AccessCode) printer;
        try
        {
            printer = BambuLanDriver.Bind(current, deadline.Token);
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new("notSent", "driver", "驱动未发送。请检查打印机登记、--device-id 序列号和访问码。");
        }

        using var client = new MqttClientFactory().CreateMqttClient();
        var session = new BambuControlSession(printer.DeviceId, printer.AccessCode);
        try
        {
            var options = BambuLanReader.CreateOptions(printer.Host, printer.DeviceId, printer.AccessCode, port, trustedRoots);
            session.Listen(client);
            if (await BambuLanReader.TryRequestReportAsync(client, options, printer.DeviceId, deadline.Token) is { } error)
                return new("notSent", "transport", $"驱动未发送。{error.Message}");
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new("notSent", "transport", "驱动未发送。无法连接打印机并订阅报告，请检查网络。");
        }

        try
        {
            await session.Ready.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("notSent", "transport", "驱动未发送。预检超时，未取得完整状态报告。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await session.SendAsync(client, request, deadline.Token);
    }
}
