using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Faber.Registry;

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

internal sealed class Subscription(string key, Guid[]? printerIds)
{
    // A target switch invalidates the shared sample, but clients still display the registration.
    private readonly HashSet<Guid> displayed = [];

    internal bool Matches(Guid printer) => printerIds is null || printerIds.Contains(printer);

    internal void Publish(Subscriber client, string type, Guid printer, Dictionary<string, JsonElement?> data)
    {
        if (!Matches(printer)) return;
        if (data.Count == 0 && !displayed.Remove(printer)) return;
        if (client.Offer(new(type, SubId: key, PrinterId: printer, Data: data)) && type == "snapshot" && data.Count != 0)
            displayed.Add(printer);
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

// Only immutable values enter the hub. Enqueue snapshots and changes under the same lock.
// Network I/O, driver calls and cancellation callbacks never run under that lock.
internal sealed class StateHub(Func<IReadOnlyList<RegisteredPrinter>> registered)
{
    internal const string ProgressTopic = "printer.progress";
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Feed> feeds = [];
    private readonly HashSet<Subscriber> listeners = [];

    private sealed class Feed(RegisteredPrinter printer)
    {
        internal RegisteredPrinter Target { get; set; } = printer;
        internal Task Worker { get; set; } = Task.CompletedTask;
        internal CancellationTokenSource? Reading { get; set; }
        internal Dictionary<string, JsonElement?>? Data { get; set; }
        internal ProgressReading? Progress { get; set; }

        internal void Reset()
        {
            Data = null;
            Progress = null;
            _ = Reading?.CancelAsync();
        }
    }

    internal void Disconnect(Subscriber client)
    {
        lock (gate)
        {
            listeners.Remove(client);
            client.Filters.Clear();
            ReleaseUnused();
        }
    }

    private bool Wanted(Guid id) => listeners.Any(c => c.Filters.Values.Any(f => f.Matches(id)));

    private void ReleaseUnused()
    {
        foreach (var (id, feed) in feeds)
        {
            if (!Wanted(id)) feed.Reset();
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
                ReleaseUnused();
                client.Offer(new("unsubscribed", id, key));
                return;
            }
            if (command is not { Op: "subscribe", Topics.Length: > 0 } || command.PrinterIds is { Length: 0 }
                || client.Filters.Count >= 32 || client.Filters.ContainsKey(key))
            {
                Invalid(client, command);
                return;
            }
            if (command.Topics.Any(t => t != ProgressTopic))
            {
                client.Offer(new("error", id, Code: "unknown_topic", Message: "未知主题。"));
                return;
            }

            // A local connection edit may have happened since the previous poll.
            if (feeds.Count != 0) RefreshTargets();
            listeners.Add(client);
            var subscription = new Subscription(key, command.PrinterIds);
            client.Filters.Add(key, subscription);
            client.Offer(new("subscribed", id, key));
            foreach (var (printer, feed) in feeds)
                if (feed.Data is not null) subscription.Publish(client, "snapshot", printer, feed.Data);
        }
    }

    private static void Invalid(Subscriber client, Command? command) =>
        client.Offer(new("error", command?.RequestId is { Length: <= 128 } id ? id : null, Code: "invalid_request", Message: "订阅参数无效。"));

    // Serialize registry snapshots with cache reads and publication. The registry
    // atomically replaces a local file and never calls a driver when listing it.
    private IReadOnlyList<RegisteredPrinter> RefreshTargets()
    {
        IReadOnlyList<RegisteredPrinter> printers;
        try
        {
            printers = registered();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // Do not publish an unverifiable observation or claim a registration was removed.
            foreach (var feed in feeds.Values) Invalidate(feed);
            return [];
        }

        var current = printers.ToDictionary(p => p.Id);
        foreach (var (id, feed) in feeds)
        {
            if (!current.TryGetValue(id, out var printer) || !Wanted(id))
            {
                if (printer is null) Broadcast("snapshot", id, new(StringComparer.Ordinal));
                feed.Reset();
                if (feed.Worker.IsCompleted) feeds.Remove(id);
            }
            else if (!feed.Target.HasSameConnection(printer))
            {
                Invalidate(feed);
                feed.Target = printer;
            }
        }
        return printers;
    }

    private void Invalidate(Feed feed)
    {
        if (feed.Progress is not null)
            Broadcast("update", feed.Target.Id, new(StringComparer.Ordinal) { ["progress"] = null });
        feed.Reset();
    }

    // Retain the old worker until it exits, even if a cancelled driver ignores its token.
    internal void Poll(Func<RegisteredPrinter, CancellationToken, Task<ProgressReading?>> read, CancellationToken token)
    {
        lock (gate)
        {
            if (listeners.Count == 0 && feeds.Count == 0) return;
            var printers = RefreshTargets();
            foreach (var printer in printers)
            {
                if (!Wanted(printer.Id)) continue;
                if (!feeds.TryGetValue(printer.Id, out var feed))
                {
                    feed = new Feed(printer);
                    feeds.Add(printer.Id, feed);
                }
                if (!feed.Worker.IsCompleted) continue;
                var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                feed.Reading = source;
                feed.Worker = Task.Run(() => ObserveAsync(feed, printer, read, source), CancellationToken.None);
            }
        }
    }

    internal Task DrainAsync()
    {
        lock (gate) return Task.WhenAll(feeds.Values.Select(f => f.Worker));
    }

    private async Task ObserveAsync(Feed feed, RegisteredPrinter printer,
        Func<RegisteredPrinter, CancellationToken, Task<ProgressReading?>> read, CancellationTokenSource source)
    {
        ProgressReading? value = null;
        try
        {
            source.Token.ThrowIfCancellationRequested();
            value = await read(printer, source.Token);
        }
        catch (Exception)
        {
            // Diagnostics may contain credentials. Report unavailable progress only.
        }
        // Serialize the shared sample once, outside the subscription lock.
        Dictionary<string, JsonElement?> data = new(StringComparer.Ordinal)
        {
            ["progress"] = value is null ? null : JsonSerializer.SerializeToElement(value, ApiJson.Default.ProgressReading)
        };
        lock (gate)
        {
            // Discard old reports even if a target switch precedes the next timer tick.
            if (!source.IsCancellationRequested) RefreshTargets();
            feed.Reading = null;
            bool cancelled = source.IsCancellationRequested || !feed.Target.HasSameConnection(printer);
            source.Dispose();
            if (cancelled) return;

            var previous = feed.Progress;
            bool snapshot = feed.Data is null || (previous is null && value is not null);
            feed.Progress = value;
            feed.Data = data;
            if (!snapshot && (value?.SameValues(previous) ?? previous is null))
                return;
            Broadcast(snapshot ? "snapshot" : "update", printer.Id, data);
        }
    }

    private void Broadcast(string type, Guid id, Dictionary<string, JsonElement?> data)
    {
        foreach (var client in listeners)
            foreach (var subscription in client.Filters.Values)
                subscription.Publish(client, type, id, data);
    }
}
