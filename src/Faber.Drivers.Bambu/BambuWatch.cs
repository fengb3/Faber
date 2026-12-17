using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Faber.Sdk;
using MQTTnet;

namespace Faber.Drivers.Bambu;

internal sealed class BambuWatch : IPrinterWatchDriver, IDisposable, IAsyncDisposable
{
    private static readonly string[] Sections = ["status", "temperatures", "errors"];
    private readonly Channel<PrinterObservation> changes = Channel.CreateBounded<PrinterObservation>(64);
    private readonly ICurrentPrinter current;
    private readonly int port;
    private readonly X509Certificate2Collection trustedRoots;
    private readonly TimeSpan firstReportTimeout;
    private readonly IMqttClient client;
    private WatchState? previous;
    private bool started;

    internal BambuWatch(ICurrentPrinter current) : this(current, 8883, BambuLanReader.TrustedRoots)
    {
    }

    internal BambuWatch(ICurrentPrinter current, int port, X509Certificate2Collection trustedRoots,
        TimeSpan? timeout = null, IMqttClient? mqttClient = null)
    {
        this.current = current;
        this.port = port;
        this.trustedRoots = trustedRoots;
        firstReportTimeout = timeout ?? TimeSpan.FromSeconds(20);
        client = mqttClient ?? new MqttClientFactory().CreateMqttClient();
    }

    [SuppressMessage("Usage", "MA0054", Justification = "Expose cancellation or a safe first-report timeout without raw connection diagnostics.")]
    public async Task<PrinterObservation> NextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (started)
            return await ReadChangeAsync(token);

        started = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(firstReportTimeout);
        try
        {
            var (host, deviceId, accessCode) = BambuLanDriver.Bind(current, deadline.Token);
            var options = BambuLanReader.CreateOptions(host, deviceId, accessCode, port, trustedRoots);
            Listen(deviceId);
            await BambuLanReader.RequestReportAsync(client, options, deviceId, deadline.Token);
            return await ReadChangeAsync(deadline.Token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("等待打印机首次监看报告超时。请检查设备和网络连接。");
        }
    }

    private async Task<PrinterObservation> ReadChangeAsync(CancellationToken token)
    {
        // WaitToReadAsync propagates the terminal error only after buffered changes are consumed.
        if (await changes.Reader.WaitToReadAsync(token) && changes.Reader.TryRead(out var change))
            return change;
        throw new IOException("打印机监看已停止。");
    }

    private void Listen(string deviceId)
    {
        var reports = new BambuReports(deviceId) { Watching = true };
        client.ApplicationMessageReceivedAsync += message =>
        {
            try
            {
                var report = message.ApplicationMessage;
                if (BambuLanReader.IsReport(report, deviceId) && reports.Merge(report.Payload, DateTimeOffset.UtcNow)
                    && reports.Latest is { } status)
                    Publish(reports.Observe(Sections), status, reports.WatchJob);
            }
            catch (Exception)
            {
                changes.Writer.TryComplete(new IOException("无法解析打印机监看报告。"));
            }
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += _ =>
        {
            changes.Writer.TryComplete(new IOException("监看时打印机断开了连接。请检查网络后重新开始监看。"));
            return Task.CompletedTask;
        };
    }

    private void Publish(PrinterObservation observation, PrinterSnapshot status, JobDetails? job)
    {
        var state = new WatchState(observation, status, job);
        if (previous is null ? !state.HasReading : state.Matches(previous))
            return;

        previous = state;
        if (!changes.Writer.TryWrite(observation))
            changes.Writer.TryComplete(new IOException("监看队列已满，输出速度跟不上打印机变化。请重新开始监看。"));
    }

    public void Dispose()
    {
        changes.Writer.TryComplete();
        client.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    // Compare typed readings, never rewriting timestamps or ordering in the delivered observation.
    private sealed class WatchState
    {
        private static readonly PrinterSnapshot Empty = new(null, null, null, null, null, null, null, null, default);
        private readonly PrinterSnapshot status;
        private readonly JobDetails? job;
        private readonly SectionResult[] sections;
        private readonly HashSet<(string Id, BambuTemperature Reading)> temperatures = [];
        private readonly HashSet<(string Name, string Coverage, string State)> sources = [];
        private readonly HashSet<(string Source, bool Cleared, uint? Attr, long Code)> alarms = [];

        internal WatchState(PrinterObservation observation, PrinterSnapshot snapshot, JobDetails? details)
        {
            job = details;
            status = snapshot with { ObservedAt = default };
            sections = observation.Sections;
            foreach (var entity in observation.Entities)
            {
                foreach (var component in entity.Components)
                {
                    if (component.Type == "bambu.temperature")
                        temperatures.Add((entity.Id, JsonSerializer.Deserialize(component.PayloadJson, BambuTemperatureJson.Default.BambuTemperature)));
                    else if (component.Type == "bambu.errors")
                        AddErrors(JsonSerializer.Deserialize(component.PayloadJson, BambuErrorsJson.Default.BambuErrorObservation)!);
                }
            }
        }

        internal bool HasReading => status != Empty || temperatures.Any(t => t.Reading != default)
            || sources.Any(source => source.State != "unknown");

        internal bool Matches(WatchState other) => status == other.status && job == other.job && sections.SequenceEqual(other.sections)
            && temperatures.SetEquals(other.temperatures) && sources.SetEquals(other.sources) && alarms.SetEquals(other.alarms);

        private void AddErrors(BambuErrorObservation errors)
        {
            foreach (var source in errors.Sources)
            {
                sources.Add((source.Source, source.Coverage, source.State));
                foreach (var item in source.Active ?? [])
                    alarms.Add((source.Source, false, item.Attr, item.Code));
                foreach (var item in source.Cleared)
                    alarms.Add((source.Source, true, item.Attr, item.Code));
            }
        }
    }
}
