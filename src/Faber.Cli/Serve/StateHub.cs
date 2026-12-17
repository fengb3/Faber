using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Faber.Registry;
using Faber.Sdk;

namespace Faber.Serve;

internal sealed record Topic([property: JsonPropertyName("topic")] string Name);

internal sealed record TopicList(Topic[] Items);

internal sealed record ProgressReading(DateTime ObservedAt, int? Percent, int? Layer, int? TotalLayers, int? RemainingMinutes)
{
    internal bool SameValues(ProgressReading? other) => other is not null && Percent == other.Percent
        && Layer == other.Layer && TotalLayers == other.TotalLayers && RemainingMinutes == other.RemainingMinutes;
}

internal sealed record Command(string Op, string RequestId, string? AccessToken = null, string? SubId = null,
    string[]? Topics = null, Guid[]? PrinterIds = null);

internal sealed record Frame(string Type, string? RequestId = null, string? SubId = null, Guid? PrinterId = null,
    Dictionary<string, JsonElement?>? Data = null, Guid? ClientId = null, string? Code = null, string? Message = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(Frame))]
[JsonSerializable(typeof(TopicList))]
internal sealed partial class EventJson : JsonSerializerContext;

internal sealed class Subscription(string key, Guid[]? printerIds, string[] topics)
{
    // A target switch invalidates the shared sample, but clients still display the registration.
    private readonly HashSet<Guid> displayed = [];

    private readonly string[] keys = topics.Select(t => t["printer.".Length..]).ToArray();

    internal void Publish(Subscriber client, Guid printer, Feed feed, bool snapshot)
    {
        if (printerIds is not null && !printerIds.Contains(printer)) return;
        bool first = !displayed.Contains(printer);
        if (first && !keys.Contains("connection", StringComparer.Ordinal) && feed.Monitor.Current.State == "unknown") return;
        snapshot |= first;
        Dictionary<string, JsonElement?> data = new(StringComparer.Ordinal);
        foreach (string name in keys.Where(k => snapshot || feed.Changed.Contains(k)))
            data[name] = feed.Data.GetValueOrDefault(name);
        if (data.Count == 0) return;
        if (client.Offer(new(snapshot ? "snapshot" : "update", SubId: key, PrinterId: printer, Data: data)))
            displayed.Add(printer);
    }

    internal void Remove(Subscriber client, Guid printer)
    {
        if (displayed.Remove(printer))
            client.Offer(new("snapshot", SubId: key, PrinterId: printer, Data: new(StringComparer.Ordinal)));
    }
}

internal sealed class Subscriber
{
    internal Channel<Frame> Queue { get; } = Channel.CreateBounded<Frame>(64);
    internal Dictionary<string, Subscription> Filters { get; } = new(StringComparer.Ordinal);

    internal TaskCompletionSource Overflow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool Offer(Frame frame)
    {
        if (Queue.Writer.TryWrite(frame)) return true;
        Overflow.TrySetResult();
        return false;
    }
}

internal sealed class Feed(RegisteredPrinter printer)
{
    internal RegisteredPrinter Target { get; set; } = printer;
    internal RegisteredPrinter? Verified { get; set; }
    internal Task Worker { get; set; } = Task.CompletedTask;
    internal CancellationTokenSource? Reading { get; set; }
    internal ConnectionMonitor Monitor { get; set; } = new();
    internal ConnectionReading Connection { get; set; } = ConnectionReading.Unknown;
    internal Dictionary<string, JsonElement?> Data { get; } = new(StringComparer.Ordinal)
    {
        ["connection"] = JsonSerializer.SerializeToElement(ConnectionReading.Unknown, ApiJson.Default.ConnectionReading)
    };
    internal HashSet<string> Changed { get; } = new(StringComparer.Ordinal);
    internal ProgressReading? Progress { get; set; }
    internal JobMonitor Jobs { get; set; } = new();
    internal JobReading? Job { get; set; }
    internal AlertMonitor Alerts { get; set; } = new();
    internal AlertReading? Alert { get; set; }
    internal void UpdateAlert(AlertReading? alert)
    {
        if (!(alert?.SameValues(Alert) ?? Alert is null)) Changed.Add("alert");
        Alert = alert;
        Data["alert"] = alert is null ? null : JsonSerializer.SerializeToElement(alert, ApiJson.Default.AlertReading);
    }

    internal bool Removed { get; set; }
}

// Serialize registry snapshots, cache reads and publication under the same lock.
// Network I/O, driver calls and cancellation callbacks never run under that lock.
internal sealed class StateHub(Func<IReadOnlyList<RegisteredPrinter>> registered, TimeProvider clock)
{
    internal const string JobTopic = "printer.job";
    internal const string ProgressTopic = "printer.progress";
    internal const string ConnectionTopic = "printer.connection";
    internal static readonly string[] Topics = [ProgressTopic, ConnectionTopic, JobTopic, "printer.alert",
        .. PartReadings.Keys.Select(key => "printer." + key)];
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Feed> feeds = [];
    private readonly HashSet<Subscriber> listeners = [];
    private readonly long epoch = clock.GetTimestamp();
    private TimeSpan Now => clock.GetElapsedTime(epoch);

    internal void Disconnect(Subscriber client)
    {
        lock (gate)
        {
            listeners.Remove(client);
            client.Filters.Clear();
        }
    }

    internal void Apply(Subscriber client, Command? command)
    {
        lock (gate)
        {
            if (command is not { SubId: { Length: > 0 and <= 128 } key, RequestId: { Length: > 0 and <= 128 } id }
                || command.AccessToken is not null)
            {
                Invalid(client, command);
                return;
            }
            if (command is { Op: "unsubscribe", Topics: null, PrinterIds: null } && client.Filters.Remove(key))
            {
                if (client.Filters.Count == 0) listeners.Remove(client);
                client.Offer(new("unsubscribed", id, key));
                return;
            }
            if (command is not { Op: "subscribe", Topics.Length: > 0 } || command.PrinterIds is { Length: 0 }
                || client.Filters.Count >= 32 || client.Filters.ContainsKey(key))
            {
                Invalid(client, command);
                return;
            }
            if (command.Topics.Any(t => !Topics.Contains(t, StringComparer.Ordinal)))
            {
                client.Offer(new("error", id, Code: "unknown_topic", Message: "未知主题。"));
                return;
            }

            // A local connection edit may have happened since the previous poll.
            if (feeds.Count != 0) RefreshTargets();
            listeners.Add(client);
            var subscription = new Subscription(key, command.PrinterIds, command.Topics);
            client.Filters.Add(key, subscription);
            client.Offer(new("subscribed", id, key));
            foreach (var (printer, feed) in feeds)
                if (!feed.Removed) subscription.Publish(client, printer, feed, true);
        }
    }

    private static void Invalid(Subscriber client, Command? command) =>
        client.Offer(new("error", command?.RequestId is { Length: <= 128 } id ? id : null, Code: "invalid_request", Message: "订阅参数无效。"));

    internal ConnectionReading Connection(RegisteredPrinter printer)
    {
        lock (gate)
        {
            RefreshTargets();
            return feeds.TryGetValue(printer.Id, out var feed) && !feed.Removed && feed.Target.MatchesObservation(printer)
                ? feed.Connection : ConnectionReading.Unknown;
        }
    }

    private IReadOnlyList<RegisteredPrinter> RefreshTargets(Feed? replacing = null)
    {
        IReadOnlyList<RegisteredPrinter> printers;
        try
        {
            printers = registered();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The registry is unreadable. Do not claim a deletion or reuse unverifiable data.
            foreach (var feed in feeds.Values)
                if (!feed.Removed) Invalidate(feed, feed.Target);
            return [];
        }

        var current = printers.ToDictionary(p => p.Id);
        foreach (var (id, feed) in feeds)
        {
            if (!current.TryGetValue(id, out var printer))
            {
                Remove(id, feed);
            }
            else if (feed.Removed || !feed.Target.MatchesObservation(printer))
            {
                Invalidate(feed, printer);
            }
            else
            {
                // The target is the registry snapshot behind the cached job. A CLI can
                // change just the association without changing the connection revision.
                // Record replaces its own feed under this lock, with a fresh identity check.
                if (feed != replacing && !JobAssociation.SameObservation(feed.Target.Association, printer.Association))
                    Publish(feed, null, alert: feed.Alert, parts: []);
                feed.Target = printer;
            }
        }
        return printers;
    }

    private void Remove(Guid id, Feed feed)
    {
        foreach (var client in listeners)
            foreach (var subscription in client.Filters.Values)
                subscription.Remove(client, id);
        feed.Removed = true;
        _ = feed.Reading?.CancelAsync();
        if (feed.Worker.IsCompleted) feeds.Remove(id);
    }

    private void Invalidate(Feed feed, RegisteredPrinter printer)
    {
        _ = feed.Reading?.CancelAsync();
        // Compare with the last successful observation, never an intermediate incomplete edit.
        if (feed.Removed || feed.Verified is { } verified && !SameDevice(verified, printer))
            feed.Verified = null;
        feed.Removed = false;
        feed.Target = printer;
        feed.Jobs = new();
        feed.Alerts = new();
        feed.Monitor = new(feed.Verified is not null);
        Publish(feed, null);
    }

    private static bool SameDevice(RegisteredPrinter verified, RegisteredPrinter current) =>
        string.Equals(verified.Driver, current.Driver, StringComparison.OrdinalIgnoreCase)
        && string.Equals(verified.Via, current.Via, StringComparison.OrdinalIgnoreCase)
        && (verified.DeviceId is not null && current.DeviceId is not null
            ? verified.DeviceId == current.DeviceId
            : verified.Host == current.Host);

    // An outstanding read retains its slot even when the driver ignores cancellation.
    internal void Poll(Func<RegisteredPrinter, CancellationToken, Task<ProbeResult>> read, CancellationToken token)
    {
        lock (gate)
        {
            if (token.IsCancellationRequested) return;
            foreach (var printer in RefreshTargets())
            {
                if (!feeds.TryGetValue(printer.Id, out var feed))
                {
                    feed = new Feed(printer);
                    feeds.Add(printer.Id, feed);
                    Publish(feed, null, initial: true);
                }
                feed.Monitor.Tick(Now);
                if (feed.Connection != feed.Monitor.Current) Publish(feed, null);
                if (!feed.Worker.IsCompleted || Now < feed.Monitor.Next || token.IsCancellationRequested) continue;
                var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                feed.Reading = source;
                feed.Worker = Task.Run(() => ObserveAsync(feed, printer, read, source, token), CancellationToken.None);
            }
        }
    }

    internal Task DrainAsync()
    {
        lock (gate) return Task.WhenAll(feeds.Values.Select(f => f.Worker));
    }

    private async Task ObserveAsync(Feed feed, RegisteredPrinter printer,
        Func<RegisteredPrinter, CancellationToken, Task<ProbeResult>> read, CancellationTokenSource source,
        CancellationToken stopping)
    {
        // The API deadline can observe host shutdown before cancellation reaches this feed.
        bool Canceled() => stopping.IsCancellationRequested || source.IsCancellationRequested;

        try
        {
            while (!Canceled())
            {
                var started = Now;
                ProbeResult result;
                try
                {
                    result = await read(printer, source.Token);
                }
                catch (Exception ex)
                {
                    // Never propagate plugin diagnostics. The monitor owns error text.
                    result = ProbeResult.Failed(ex switch
                    {
                        MissingPrinterDriverException => ProbeFailure.DriverUnavailable,
                        IOException or TimeoutException or OperationCanceledException => ProbeFailure.Transport,
                        _ => ProbeFailure.Unknown
                    });
                }
                lock (gate)
                {
                    if (Canceled()) return;
                    RefreshTargets(feed);
                    if (Canceled() || !feed.Target.MatchesObservation(printer)) return;
                    if (!Record(feed, printer, result, started)) return;
                }
            }
        }
        finally
        {
            lock (gate) feed.Reading = null;
            source.Dispose();
        }
    }

    private bool Record(Feed feed, RegisteredPrinter printer, ProbeResult result, TimeSpan started)
    {
        if (result.Failure is null) feed.Verified = printer;
        bool retryNow = feed.Monitor.Record(result.Failure, started, Now);
        var alert = result.Alerts is null ? null : feed.Alerts.Observe(result.Alerts, feed.Alert is null);
        if (result.Job?.SupersededBy(feed.Target.Association, printer.Association) == true)
        {
            // The device answered, but neither job nor progress belongs to a usable sample.
            // Keep the private candidate for the next verified report.
            Publish(feed, null, alert: alert, parts: result.Parts);
            return retryNow;
        }
        var job = result.Job is null || result.Progress is null ? null
            : feed.Jobs.Observe(result.Job, result.Progress.ObservedAt);
        if (result.Job?.Tracking.Disposition == JobDisposition.EvidenceOnly)
            Publish(feed, null, alert: alert, parts: result.Parts);
        else
            Publish(feed, result.Progress, job, alert, result.Parts);
        return retryNow;
    }

    private void Publish(Feed feed, ProgressReading? progress, JobReading? job = null, AlertReading? alert = null,
        Dictionary<string, JsonElement>? parts = null, bool initial = false)
    {
        var connection = feed.Monitor.Current;
        bool connectionChanged = connection != feed.Connection;
        bool progressChanged = !(progress?.SameValues(feed.Progress) ?? feed.Progress is null);
        bool jobChanged = !(job?.SameValues(feed.Job) ?? feed.Job is null);
        bool snapshot = initial || (feed.Connection.State == "unknown" && connectionChanged)
            || (progress is not null && feed.Progress is null);
        feed.Connection = connection;
        feed.Progress = progress;
        feed.Job = job;
        feed.Changed.Clear();
        if (jobChanged) feed.Changed.Add("job");
        if (progressChanged) feed.Changed.Add("progress");
        if (connectionChanged) feed.Changed.Add("connection");
        feed.UpdateAlert(alert);
        PartReadings.Apply(feed, parts);
        feed.Data["job"] = job is null ? null : JsonSerializer.SerializeToElement(job, ApiJson.Default.JobReading);
        if (connectionChanged)
            feed.Data["connection"] = JsonSerializer.SerializeToElement(connection, ApiJson.Default.ConnectionReading);
        feed.Data["progress"] = progress is null ? null : JsonSerializer.SerializeToElement(progress, ApiJson.Default.ProgressReading);
        if (!snapshot && feed.Changed.Count == 0) return;
        foreach (var client in listeners)
            foreach (var subscription in client.Filters.Values)
                subscription.Publish(client, feed.Target.Id, feed, snapshot);
    }
}
