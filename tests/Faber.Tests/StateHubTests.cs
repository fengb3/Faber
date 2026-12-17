using System.Text.Json;
using Faber.Registry;
using Faber.Serve;

namespace Faber.Tests;

public sealed class StateHubTests
{
    private readonly RegisteredPrinter desk = new(Guid.NewGuid(), "desk", "moonraker", "lan", "127.0.0.1", null);
    private readonly RegisteredPrinter other = new(Guid.NewGuid(), "other", "moonraker", "lan", "127.0.0.1", null);
    private readonly TestClock clock = new();
    private readonly StateHub hub;
    private RegisteredPrinter[] printers = [];
    private readonly Subscriber first = new();
    private readonly Subscriber second = new();
    private readonly ProgressReading initial = new(DateTime.UnixEpoch, 30, 6, 20, 10);

    public StateHubTests() => hub = new(() => printers, clock);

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
        Poll([desk], Read, CancellationToken.None);
        Subscribe(second);
        Poll([desk], Read, CancellationToken.None);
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
        clock.Advance(30);
        await SampleAsync(initial);
        Assert.Equal("snapshot", Next(first).Type);
    }

    [Fact]
    public async Task Wildcard_matches_new_printers_and_unsubscribe_is_a_final_barrier()
    {
        Subscribe(first);
        SubscribeAll(first);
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
        Poll([], (_, _) => throw new InvalidOperationException(), CancellationToken.None);
        Assert.Empty(Next(first).Data!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_after_switch_clears_only_subscriptions_that_saw_the_old_id(bool blockFirstRead)
    {
        SubscribeAll(first);
        Poll([desk], (_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
        await hub.DrainAsync();
        Assert.Equal(30, Progress(Next(first)).GetProperty("percent").GetInt32());
        Subscribe(first); // A second subscription gets its snapshot from cache.
        Assert.Equal("snapshot", Next(first).Type);

        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers = [desk with { ConnectionRevision = Guid.NewGuid() }];
        if (blockFirstRead)
        {
            Poll(printers, (_, token) =>
            {
                started.SetResult(token);
                return late.Task;
            }, CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        SubscribeAll(second); // Also detects a switch between polls.
        foreach (var frame in new[] { Next(first), Next(first) })
        {
            Assert.Equal("update", frame.Type);
            Assert.Null(frame.Data!["progress"]);
        }
        Assert.False(second.Queue.Reader.TryPeek(out _));
        // Even on the same connection, a new subscription hasn't seen this printer.
        hub.Apply(first, new("subscribe", "3", SubId: "late", Topics: ["printer.progress"], PrinterIds: [desk.Id]));
        Assert.Equal("subscribed", Next(first).Type);

        var fresh = desk with { Id = Guid.NewGuid() };
        if (blockFirstRead)
        {
            Poll([], (_, _) => throw new InvalidOperationException(), CancellationToken.None);
            Poll([], (_, _) => throw new InvalidOperationException(), CancellationToken.None);
            Assert.True((await started.Task).IsCancellationRequested);
        }
        Poll([fresh], (_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
        late.SetResult(initial with { Percent = 41 });
        await hub.DrainAsync();

        AssertRemovals();
        Poll([fresh], (_, _) => Task.FromResult<ProgressReading?>(initial with { Percent = 42 }), CancellationToken.None);
        await hub.DrainAsync();
        AssertReplacement(first, fresh.Id);
        AssertReplacement(second, fresh.Id);
    }

    private static void AssertReplacement(Subscriber client, Guid id)
    {
        var snapshot = Next(client);
        Assert.Equal("snapshot", snapshot.Type);
        Assert.Equal("all", snapshot.SubId);
        Assert.Equal(id, snapshot.PrinterId);
        Assert.Equal(30, Progress(snapshot).GetProperty("percent").GetInt32());
        var update = Next(client);
        Assert.Equal("update", update.Type);
        Assert.Equal("all", update.SubId);
        Assert.Equal(id, update.PrinterId);
        Assert.Equal(42, Progress(update).GetProperty("percent").GetInt32());
        Assert.False(client.Queue.Reader.TryPeek(out _));
    }

    private void AssertRemovals()
    {
        var removals = new[] { Next(first), Next(first) };
        Assert.Contains(removals, frame => frame.SubId == "all");
        Assert.Contains(removals, frame => frame.SubId == "desk");
        Assert.All(removals, frame =>
        {
            Assert.Equal("snapshot", frame.Type);
            Assert.Equal(desk.Id, frame.PrinterId);
            Assert.Empty(frame.Data!);
        });
    }

    [Fact]
    public async Task Reused_subscription_ids_do_not_inherit_visibility_after_cancel_or_disconnect()
    {
        SubscribeAll(first);
        SubscribeAll(second);
        Poll([desk], (_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
        await hub.DrainAsync();
        Next(first);
        Next(second);
        printers = [desk with { ConnectionRevision = Guid.NewGuid() }];
        hub.Apply(first, new("subscribe", "4", SubId: "late", Topics: ["printer.progress"]));
        Assert.Null(Next(first).Data!["progress"]);
        Assert.Equal("subscribed", Next(first).Type);
        Assert.Null(Next(second).Data!["progress"]);
        hub.Apply(first, new("unsubscribe", "5", SubId: "all"));
        Assert.Equal("unsubscribed", Next(first).Type);
        SubscribeAll(first);
        hub.Disconnect(second);
        SubscribeAll(second);
        Poll([], (_, _) => throw new InvalidOperationException(), CancellationToken.None);
        Assert.False(first.Queue.Reader.TryPeek(out _));
        Assert.False(second.Queue.Reader.TryPeek(out _));
        hub.Disconnect(first);
        hub.Disconnect(second);
        Assert.Empty(first.Filters);
        Assert.Empty(second.Filters);
    }

    private void SubscribeAll(Subscriber client)
    {
        hub.Apply(client, new("subscribe", "2", SubId: "all", Topics: ["printer.progress"]));
        Assert.Equal("subscribed", Next(client).Type);
    }

    [Fact]
    public async Task Last_disconnect_keeps_collection_and_replacement_sees_fresh_cache()
    {
        Subscribe(first);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Poll([desk], (_, token) =>
        {
            started.SetResult(token);
            return finish.Task;
        }, CancellationToken.None);
        var cancellation = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        hub.Disconnect(first);
        Assert.False(cancellation.IsCancellationRequested);
        finish.SetResult(initial);
        await hub.DrainAsync();
        await SampleAsync(initial with { Percent = 65 });
        Subscribe(second);
        var snapshot = Next(second);
        Assert.Equal("snapshot", snapshot.Type);
        Assert.Equal(65, Progress(snapshot).GetProperty("percent").GetInt32());
        Assert.False(second.Queue.Reader.TryPeek(out _));
        Assert.False(first.Queue.Reader.TryPeek(out _));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(30)]
    public async Task Connection_switch_invalidates_the_cache_and_rejects_late_results(int percent)
    {
        Subscribe(first);
        await SampleAsync(initial);
        Assert.Equal(30, Progress(Next(first)).GetProperty("percent").GetInt32());
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Poll([desk], (_, token) =>
        {
            started.SetResult(token);
            return finish.Task;
        }, CancellationToken.None);
        var oldToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        int reads = 0;
        var replacement = desk with { Host = "127.0.0.1:9999", ConnectionRevision = Guid.NewGuid() };
        Task<ProgressReading?> Read(RegisteredPrinter printer, CancellationToken token)
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<ProgressReading?>(initial with { Percent = percent });
        }
        Poll([replacement], Read, CancellationToken.None);
        Subscribe(second);
        Poll([replacement], Read, CancellationToken.None);
        finish.SetResult(initial with { Percent = 41 });
        await hub.DrainAsync();
        Assert.True(oldToken.IsCancellationRequested);
        Assert.Equal(0, reads);
        var unavailable = Next(first);
        Assert.Equal("update", unavailable.Type);
        Assert.Null(unavailable.Data!["progress"]);
        Assert.False(first.Queue.Reader.TryPeek(out _));
        Assert.False(second.Queue.Reader.TryPeek(out _));
        Poll([replacement], Read, CancellationToken.None);
        await hub.DrainAsync();
        Assert.Equal(1, reads);
        foreach (var client in new[] { first, second })
        {
            var snapshot = Next(client);
            Assert.Equal("snapshot", snapshot.Type);
            Assert.Equal(percent, Progress(snapshot).GetProperty("percent").GetInt32());
            Assert.False(client.Queue.Reader.TryPeek(out _));
            hub.Disconnect(client);
        }
        Poll([replacement], Read, CancellationToken.None);
        await hub.DrainAsync();
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Between_polls_a_new_subscription_or_a_late_read_can_detect_the_switch(bool joinFirst)
    {
        Subscribe(first);
        await SampleAsync(initial);
        Next(first);
        var pending = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Poll([desk], (_, _) => pending.Task, CancellationToken.None);
        printers = [desk with { ConnectionRevision = Guid.NewGuid() }];
        if (joinFirst) Subscribe(second);
        pending.SetResult(initial with { Percent = 41 });
        await hub.DrainAsync();
        if (!joinFirst) Subscribe(second);
        Assert.Null(Next(first).Data!["progress"]);
        Assert.False(first.Queue.Reader.TryPeek(out _));
        Assert.False(second.Queue.Reader.TryPeek(out _));
        Poll(printers, (_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
        await hub.DrainAsync();
        Assert.Equal("snapshot", Next(first).Type);
        Assert.Equal("snapshot", Next(second).Type);
    }

    [Fact]
    public async Task Rename_keeps_the_snapshot_but_revision_or_target_alone_resets_it()
    {
        Subscribe(first);
        await SampleAsync(initial);
        Next(first);
        var renamed = desk with { Name = "new-name" };
        Poll([renamed], (_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
        await hub.DrainAsync();
        Assert.False(first.Queue.Reader.TryPeek(out _));
        Subscribe(second);
        Assert.Equal("snapshot", Next(second).Type);
        foreach (var printer in new[]
        {
            renamed with { Host = "127.0.0.1:8181" },
            renamed with { DeviceId = "fake" },
            renamed with { DeviceId = "fake", ConnectionRevision = Guid.NewGuid() }
        })
        {
            Poll([printer], (_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
            await hub.DrainAsync();
            foreach (var client in new[] { first, second })
            {
                Assert.Null(Next(client).Data!["progress"]);
                Assert.Equal("snapshot", Next(client).Type);
            }
        }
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
        Poll([desk, other], (_, _) => Task.FromResult(value), CancellationToken.None);
        return hub.DrainAsync();
    }

    private void Poll(RegisteredPrinter[] current, Func<RegisteredPrinter, CancellationToken, Task<ProgressReading?>> read,
        CancellationToken token)
    {
        printers = current;
        clock.Advance(2);
        hub.Poll(async (p, ct) =>
        {
            var value = await read(p, ct);
            return value is null ? ProbeResult.Failed(Faber.Sdk.ProbeFailure.Transport) : new(value, null);
        }, token);
    }
}
