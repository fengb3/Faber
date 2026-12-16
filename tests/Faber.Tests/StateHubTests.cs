using System.Text.Json;
using Faber.Registry;
using Faber.Serve;

namespace Faber.Tests;

public sealed class StateHubTests
{
    private readonly RegisteredPrinter desk = new(Guid.NewGuid(), "desk", "moonraker", "lan", "127.0.0.1", null);
    private readonly RegisteredPrinter other = new(Guid.NewGuid(), "other", "moonraker", "lan", "127.0.0.1", null);
    private readonly StateHub hub;
    private RegisteredPrinter[] printers = [];
    private readonly Subscriber first = new();
    private readonly Subscriber second = new();
    private readonly ProgressReading initial = new(DateTime.UnixEpoch, 30, 6, 20, 10);

    public StateHubTests() => hub = new(() => printers);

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
        Poll([desk, other], Read, CancellationToken.None);
        Subscribe(second);
        Poll([desk, other], Read, CancellationToken.None);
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
        Poll([], (_, _) => throw new InvalidOperationException(), CancellationToken.None);
        Assert.Empty(Next(first).Data!);
    }

    [Fact]
    public async Task Last_disconnect_cancels_collection_and_late_result_cannot_reach_replacement()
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
        Assert.Equal(1, reads);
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
        hub.Poll((_, _) => Task.FromResult<ProgressReading?>(initial), CancellationToken.None);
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
        hub.Poll(read, token);
    }
}
