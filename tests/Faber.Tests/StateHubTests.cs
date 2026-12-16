using System.Text.Json;
using Faber.Registry;
using Faber.Serve;

namespace Faber.Tests;

public sealed class StateHubTests
{
    private readonly RegisteredPrinter desk = new(Guid.NewGuid(), "desk", "moonraker", "lan", "127.0.0.1", null);
    private readonly RegisteredPrinter other = new(Guid.NewGuid(), "other", "moonraker", "lan", "127.0.0.1", null);
    private readonly StateHub hub = new();
    private readonly Subscriber first = new();
    private readonly Subscriber second = new();
    private readonly ProgressReading initial = new(DateTime.UnixEpoch, 30, 6, 20, 10);

    [Fact]
    public async Task Subscription_during_shared_read_starts_with_cached_snapshot_and_preserves_order()
    {
        Subscribe(first);
        await SampleAsync(initial);
        Assert.Equal("snapshot", Next(first).Type);
        var pending = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<ProgressReading?> Read(RegisteredPrinter printer, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return pending.Task.WaitAsync(token);
        }
        hub.Poll([desk, other], Read, CancellationToken.None);
        Subscribe(second);
        hub.Poll([desk, other], Read, CancellationToken.None);
        pending.SetResult(initial with { Percent = 31, Layer = null });
        await hub.DrainAsync();
        Assert.Equal(1, calls);
        var snapshot = Next(second);
        Assert.Equal("snapshot", snapshot.Type);
        Assert.Equal(30, Progress(snapshot).GetProperty("percent").GetInt32());
        foreach (var client in new[] { first, second })
        {
            var update = Next(client);
            Assert.Equal("update", update.Type);
            var value = Progress(update);
            Assert.Equal(31, value.GetProperty("percent").GetInt32());
            Assert.Equal(JsonValueKind.Null, value.GetProperty("layer").ValueKind);
            Assert.Equal(5, value.EnumerateObject().Count());
        }
    }

    [Fact]
    public async Task Timestamp_only_change_is_silent_but_refreshes_the_next_snapshot()
    {
        Subscribe(first);
        await SampleAsync(initial);
        Next(first);
        var newer = initial with { ObservedAt = initial.ObservedAt.AddSeconds(3) };
        await SampleAsync(newer);
        Assert.False(first.Queue.Reader.TryPeek(out _));
        Subscribe(second);
        Assert.Equal(newer.ObservedAt, Progress(Next(second)).GetProperty("observedAt").GetDateTime());
        await SampleAsync(null);
        Assert.Null(Next(first).Data!["progress"]);
        await SampleAsync(null);
        Assert.False(first.Queue.Reader.TryPeek(out _));
        await SampleAsync(initial);
        Assert.Equal("snapshot", Next(first).Type);
    }

    [Fact]
    public async Task Wildcard_matches_new_printers_and_unsubscribe_is_a_final_barrier()
    {
        Subscribe(first);
        hub.Apply(first, new("subscribe", "2", SubId: "all", Topics: ["printer.progress"]));
        Assert.Equal("subscribed", Next(first).Type);
        await SampleAsync(initial);
        var frames = new[] { Next(first), Next(first), Next(first) };
        Assert.All(frames, f => Assert.Equal("snapshot", f.Type));
        Assert.Equal("all", Assert.Single(frames, f => f.PrinterId == other.Id).SubId);
        hub.Apply(first, new("unsubscribe", "3", SubId: "all"));
        Assert.Equal("unsubscribed", Next(first).Type);
        await SampleAsync(initial with { Layer = 7 });
        var update = Next(first);
        Assert.Equal(desk.Id, update.PrinterId);
        Assert.Equal("desk", update.SubId);
        Assert.False(first.Queue.Reader.TryPeek(out _));
        hub.Poll([], (_, _) => throw new InvalidOperationException(), CancellationToken.None);
        Assert.Empty(Next(first).Data!);
    }

    [Fact]
    public async Task Last_disconnect_cancels_collection_and_late_result_cannot_reach_replacement()
    {
        Subscribe(first);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Poll([desk], (_, token) =>
        {
            started.SetResult(token);
            return finish.Task;
        }, CancellationToken.None);
        var cancellation = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        hub.Disconnect(first);
        Assert.True(cancellation.IsCancellationRequested);
        Subscribe(second);
        finish.SetResult(initial);
        await hub.DrainAsync();
        await SampleAsync(initial with { Percent = 65 });
        var snapshot = Next(second);
        Assert.Equal("snapshot", snapshot.Type);
        Assert.Equal(65, Progress(snapshot).GetProperty("percent").GetInt32());
        Assert.False(second.Queue.Reader.TryPeek(out _));
        Assert.False(first.Queue.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Invalid_commands_do_not_mutate_an_existing_subscription()
    {
        Subscribe(first);
        Command valid = new("subscribe", "request", SubId: "test", Topics: ["printer.progress"]);
        foreach (var command in new[] { valid with { Topics = [] }, valid with { PrinterIds = [] },
                     valid with { SubId = "desk" }, valid with { Op = "control" }, valid with { Topics = ["secret"] } })
        {
            hub.Apply(first, command);
            var error = Next(first);
            Assert.Equal("error", error.Type);
            Assert.Equal("request", error.RequestId);
            Assert.DoesNotContain("secret", error.Message!, StringComparison.Ordinal);
        }
        await SampleAsync(initial);
        Assert.Equal("desk", Next(first).SubId);
        Assert.False(first.Queue.Reader.TryPeek(out _));
    }

    private static JsonElement Progress(Frame frame) => frame.Data!["progress"]!.Value;

    private static Frame Next(Subscriber client)
    {
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        return frame;
    }

    private void Subscribe(Subscriber client)
    {
        hub.Apply(client, new("subscribe", "1", SubId: "desk", Topics: ["printer.progress"], PrinterIds: [desk.Id]));
        Assert.Equal("subscribed", Next(client).Type);
    }

    private Task SampleAsync(ProgressReading? value)
    {
        hub.Poll([desk, other], (_, _) => Task.FromResult(value), CancellationToken.None);
        return hub.DrainAsync();
    }
}
