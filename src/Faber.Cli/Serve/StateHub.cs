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
    string[]? Topics = null, Guid[]? PrinterIds = null)
{
    internal bool Matches(Guid printer) => PrinterIds is null || PrinterIds.Contains(printer);
}

internal sealed record Frame(string Type, string? RequestId = null, string? SubId = null, Guid? PrinterId = null,
    Dictionary<string, JsonElement?>? Data = null, Guid? ClientId = null, string? Code = null, string? Message = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(Frame))]
[JsonSerializable(typeof(TopicList))]
internal sealed partial class EventJson : JsonSerializerContext;

internal sealed class Subscriber
{
    internal Channel<Frame> Queue { get; } = Channel.CreateBounded<Frame>(64);
    internal Dictionary<string, Command> Filters { get; } = new(StringComparer.Ordinal);

    internal TaskCompletionSource Overflow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Offer(Frame frame)
    {
        if (!Queue.Writer.TryWrite(frame)) Overflow.TrySetResult();
    }
}

// Only immutable values enter the hub. Enqueue snapshots and changes under the same lock.
// Network I/O, driver calls and cancellation callbacks never run under that lock.
internal sealed class StateHub
{
    internal const string ProgressTopic = "printer.progress";
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Feed> feeds = [];
    private readonly HashSet<Subscriber> listeners = [];

    private sealed class Feed
    {
        internal Task Worker { get; set; } = Task.CompletedTask;
        internal CancellationTokenSource? Reading { get; set; }
        internal Dictionary<string, JsonElement?>? Data { get; set; }
        internal ProgressReading? Progress { get; set; }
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
            if (Wanted(id)) continue;
            feed.Data = null;
            feed.Progress = null;
            _ = feed.Reading?.CancelAsync();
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

            listeners.Add(client);
            client.Filters.Add(key, command);
            client.Offer(new("subscribed", id, key));
            foreach (var (printer, feed) in feeds)
                if (feed.Data is not null && command.Matches(printer))
                    client.Offer(new("snapshot", SubId: key, PrinterId: printer, Data: feed.Data));
        }
    }

    private static void Invalid(Subscriber client, Command? command) =>
        client.Offer(new("error", command?.RequestId is { Length: <= 128 } id ? id : null, Code: "invalid_request", Message: "订阅参数无效。"));

    // Keep cancelled workers until they finish. A quick re-subscription must neither
    // start an overlapping driver call nor inherit a pre-disconnect observation.
    internal void Poll(IReadOnlyList<RegisteredPrinter> printers,
        Func<RegisteredPrinter, CancellationToken, Task<ProgressReading?>> read, CancellationToken token)
    {
        lock (gate)
        {
            var registered = printers.Select(p => p.Id).ToHashSet();
            foreach (var (id, feed) in feeds)
            {
                if (registered.Contains(id) && Wanted(id)) continue;
                if (feed.Data is not null) Broadcast("snapshot", id, new(StringComparer.Ordinal));
                feed.Data = null;
                _ = feed.Reading?.CancelAsync();
                if (feed.Worker.IsCompleted) feeds.Remove(id);
            }
            foreach (var printer in printers)
            {
                if (!Wanted(printer.Id)) continue;
                if (!feeds.TryGetValue(printer.Id, out var feed))
                {
                    feed = new Feed();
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
            feed.Reading = null;
            bool cancelled = source.IsCancellationRequested;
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
            foreach (var (key, filter) in client.Filters)
                if (filter.Matches(id)) client.Offer(new(type, SubId: key, PrinterId: id, Data: data));
    }
}
