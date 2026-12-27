using System.Diagnostics.CodeAnalysis;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;
using SuperCli.Plugins;

namespace Faber;

internal sealed class BoundPrinter(IServiceProvider provider, PrinterDriverRegistration registration)
{
    private readonly string key = PrinterDrivers.Key(registration.Id, registration.Via);
    public IPrinterDriver Driver => registration.Driver;
    public IPrinterStorageDriver? Storage => provider.GetKeyedService<IPrinterStorageDriver>(key);
    public IPrinterJobDriver? Jobs => provider.GetKeyedService<IPrinterJobDriver>(key);
    public IPrinterJobObjectDriver? Objects => provider.GetKeyedService<IPrinterJobObjectDriver>(key);
    public IPrinterControlDriver? Control => provider.GetKeyedService<IPrinterControlDriver>(key);
    public CurrentPrinter Current => provider.GetRequiredService<CurrentPrinter>();
    public IPrinterStatusPolicy? StatusPolicy => provider.GetKeyedService<IPrinterStatusPolicy>(key);
    public IPrinterProbeDriver? Probe => provider.GetKeyedService<IPrinterProbeDriver>(key);
    public IPrinterWatchDriver? Watch => provider.GetKeyedService<IPrinterWatchDriver>(key);
    public IPrinterCameraDriver? Camera => provider.GetKeyedService<IPrinterCameraDriver>(key);
    public bool HasCameraStream => provider.GetRequiredService<IServiceProviderIsKeyedService>()
        .IsKeyedService(typeof(IPrinterCameraStreamDriver), key);
    public IPrinterCameraStreamDriver? CameraStream => provider.GetKeyedService<IPrinterCameraStreamDriver>(key);
}

internal sealed class PrinterSession(Func<PluginServiceScope> createScope)
{
    public Task<T> RunAsync<T>(RegisteredPrinter printer, Func<BoundPrinter, CancellationToken, Task<T>> operation,
        CancellationToken token) => RunCoreAsync(printer, operation, savedOnly: false, null, token);

    internal Task<T> RunAsync<T>(RegisteredPrinter printer, Func<BoundPrinter, CancellationToken, Task<T>> operation,
        Action onCleanupFailure, CancellationToken token) => RunCoreAsync(printer, operation, savedOnly: false, onCleanupFailure, token);

    internal Task<T> RunServiceAsync<T>(RegisteredPrinter printer, Func<BoundPrinter, CancellationToken, Task<T>> operation,
        CancellationToken token) => RunCoreAsync(printer, operation, savedOnly: true, null, token);

    private async Task<T> RunCoreAsync<T>(RegisteredPrinter printer, Func<BoundPrinter, CancellationToken, Task<T>> operation,
        bool savedOnly, Action? onCleanupFailure, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = createScope();
        Task<T> result;
        bool cleanupFailed = false;
        try
        {
            result = InvokeAsync(scope.ServiceProvider, printer, operation, savedOnly, token);
            // Finish the operation before disposal. Keep cancellation and command errors ahead of cleanup errors.
            await ((Task)result).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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
                onCleanupFailure?.Invoke();
            }
        }

        token.ThrowIfCancellationRequested();
        if (cleanupFailed && result.IsCompletedSuccessfully) throw new InvalidOperationException("打印机驱动清理资源失败，请稍后重试。");
        return await result;
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Raw plugin exceptions can contain issued credentials, including inside nested diagnostics.")]
    private static async Task<T> InvokeAsync<T>(IServiceProvider provider, RegisteredPrinter printer,
        Func<BoundPrinter, CancellationToken, Task<T>> operation, bool savedOnly, CancellationToken token)
    {
        using var call = PluginApplicationSession.EnterLocalCommand(provider);
        var current = provider.GetRequiredService<CurrentPrinter>();
        current.Bind(printer, savedOnly: savedOnly);
        try
        {
            var registration = provider.GetRequiredService<PrinterDrivers>().Resolve(printer.Driver, printer.Via);
            return await operation(new BoundPrinter(provider, registration), token);
        }
        catch (PluginServiceException ex)
        {
            throw new InvalidOperationException(current.SafeError(ex.Reason));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("驱动提前结束了读取，请检查打印机连接或稍后重试。");
        }
    }
}
