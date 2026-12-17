using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;

namespace Faber.Tests;

public sealed class ConnectionMonitorTests
{
    private readonly TestClock clock = new();
    private readonly Subscriber client = new();
    private readonly StateHub hub;
    private RegisteredPrinter printer = new(Guid.NewGuid(), "bench", "bambu", "lan", "127.0.0.1", "TEST123", true);
    private readonly ProbeResult fresh = new(new(DateTime.UnixEpoch, 30, 1, 4, 5), null);

    public ConnectionMonitorTests() => hub = new(() => [printer], clock);

    [Fact]
    public async Task Unsubscribed_idle_printer_is_probed_and_repeated_identical_reports_keep_it_online()
    {
        int calls = 0;
        for (int i = 0; i < 32; i++)
        {
            hub.Poll((_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(fresh);
            }, CancellationToken.None);
            await hub.DrainAsync();
            Assert.Equal("online", hub.Connection(printer).State);
            if (i == 2)
            {
                Subscribe();
                AssertState("snapshot", "online");
            }
            clock.Advance(2);
        }
        Assert.Equal(32, calls);
        Assert.False(client.Queue.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Short_outage_immediately_retries_and_replaces_all_matching_topics_even_with_same_values()
    {
        await ReadAsync(fresh);
        Subscribe();
        AssertState("snapshot", "online");
        var connection = new Subscriber();
        hub.Apply(connection, new("subscribe", "1", SubId: "c", Topics: ["printer.connection"]));
        Next(connection);
        Assert.Single(Next(connection).Data!);
        int calls = 0;
        clock.Advance(2);
        hub.Poll((_, _) => Task.FromResult(++calls == 1 ? ProbeResult.Failed(ProbeFailure.Transport) : fresh), CancellationToken.None);
        await hub.DrainAsync();
        Assert.Equal(2, calls);
        Assert.Null(AssertState("update", "reconnecting").Data!["progress"]);
        Assert.NotNull(AssertState("snapshot", "online").Data!["progress"]);
        Assert.Single(Next(connection).Data!);
        Assert.Single(Next(connection).Data!);
        await ReadAsync(new(fresh.Progress! with { Percent = 33 }, null));
        var delta = Next(client);
        Assert.Equal("update", delta.Type);
        Assert.Equal("progress", Assert.Single(delta.Data!).Key);
        Assert.False(connection.Queue.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Startup_outage_observes_retry_schedule_and_recovers_without_client_reconnect()
    {
        Subscribe();
        var attempts = new List<long>();
        for (int i = 0; i <= 90; i++)
        {
            hub.Poll((_, _) =>
            {
                attempts.Add(clock.GetTimestamp());
                return Task.FromResult(i == 90 ? fresh : ProbeResult.Failed(ProbeFailure.Transport));
            }, CancellationToken.None);
            await hub.DrainAsync();
            string expected = i switch { < 30 => "reconnecting", < 90 => "offline", _ => "online" };
            Assert.Equal(expected, hub.Connection(printer).State);
            clock.Advance(1);
        }
        Assert.Equal([0, 0, 1, 3, 7, 15, 30, 60, 90], attempts);
        AssertState("snapshot", "unknown");
        AssertState("snapshot", "reconnecting");
        Assert.Single(AssertState("update", "offline").Data!);
        Assert.NotNull(AssertState("snapshot", "online").Data!["progress"]);
    }

    [Fact]
    public async Task Silent_retry_does_not_defer_offline_or_block_other_device_and_shutdown_drains_both()
    {
        var other = printer with { Id = Guid.NewGuid() };
        RegisteredPrinter[] devices = [other];
        var fleet = new StateHub(() => devices, clock);
        using var stop = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        int released = 0;
        async Task<ProbeResult> Read(RegisteredPrinter p, CancellationToken token)
        {
            if (p.Id == other.Id)
            {
                if (clock.GetTimestamp() >= 30) advanced.TrySetResult();
                return fresh;
            }
            if (++probes == 1) return ProbeResult.Failed(ProbeFailure.Transport);
            waiting.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                return fresh;
            }
            finally
            {
                Interlocked.Increment(ref released);
            }
        }
        fleet.Poll(Read, stop.Token);
        await fleet.DrainAsync();
        devices = [printer, other];
        fleet.Poll(Read, stop.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
        Assert.Equal("reconnecting", fleet.Connection(printer).State);
        clock.Advance(30);
        fleet.Poll(Read, stop.Token);
        await advanced.Task.WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
        Assert.Equal("offline", fleet.Connection(printer).State);
        Assert.Equal(2, probes);
        await stop.CancelAsync();
        await fleet.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(1, released);
    }

    [Theory]
    [InlineData(ProbeFailure.Authentication, "authenticationFailed")]
    [InlineData(ProbeFailure.Permission, "permissionDenied")]
    [InlineData(ProbeFailure.Certificate, "certificateError")]
    [InlineData(ProbeFailure.Configuration, "invalidConfiguration")]
    [InlineData(ProbeFailure.DriverUnavailable, "driverUnavailable")]
    [InlineData(ProbeFailure.Protocol, "protocolError")]
    [InlineData(ProbeFailure.Unknown, "unknown")]
    public async Task Error_is_stable_and_rotation_bypasses_backoff(ProbeFailure failure, string code)
    {
        await ReadAsync(ProbeResult.Failed(failure));
        Subscribe();
        var frame = AssertState("snapshot", "error");
        Assert.Equal(code, frame.Data!["connection"]!.Value.GetProperty("error").GetProperty("code").GetString());
        Assert.Null(frame.Data["progress"]);
        printer = printer with { Name = "renamed" };
        await ReadAsync(fresh);
        Assert.Equal("error", hub.Connection(printer).State);
        printer = printer with { ConnectionRevision = Guid.NewGuid() };
        await ReadAsync(fresh);
        AssertState("update", "unknown");
        AssertState("snapshot", "online");
    }

    [Theory]
    [InlineData(ProbeFailure.MissingCredential, "missingCredential")]
    [InlineData(ProbeFailure.MissingConfiguration, "invalidConfiguration")]
    public async Task Missing_configuration_depends_on_prior_contact_with_this_device(ProbeFailure missing, string expected)
    {
        await ReadAsync(ProbeResult.Failed(missing));
        Assert.Equal("unconfigured", hub.Connection(printer).State);
        printer = printer with { ConnectionRevision = Guid.NewGuid() };
        await ReadAsync(fresh);
        printer = printer with { HasSavedAccessCode = false };
        await ReadAsync(ProbeResult.Failed(missing));
        Assert.Equal(expected, hub.Connection(printer).Error!.Code);
        printer = printer with { DeviceId = "OTHER" };
        await ReadAsync(ProbeResult.Failed(missing));
        Assert.Equal("unconfigured", hub.Connection(printer).State);
    }

    [Theory]
    [InlineData("OTHER", "127.0.0.1", "unconfigured")]
    [InlineData("TEST123", "127.0.0.2", "error")]
    public async Task Missing_serial_does_not_erase_the_last_verified_identity(string serial, string host, string state)
    {
        await ReadAsync(fresh);
        printer = printer with { DeviceId = null, HasSavedAccessCode = false };
        await ReadAsync(ProbeResult.Failed(ProbeFailure.MissingConfiguration));
        Assert.Equal("invalidConfiguration", hub.Connection(printer).Error!.Code);
        printer = printer with { DeviceId = serial, Host = host };
        await ReadAsync(ProbeResult.Failed(ProbeFailure.MissingCredential));
        Assert.Equal(state, hub.Connection(printer).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_stop_discards_a_late_callback_even_before_the_feed_token_is_canceled(bool success)
    {
        Subscribe();
        await ReadAsync(fresh);
        AssertState("snapshot", "unknown");
        AssertState("snapshot", "online");
        clock.Advance(2);
        using var stop = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = new TaskCompletionSource<ProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        hub.Poll((_, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            return pending.Task;
        }, stop.Token);
        await entered.Task.WaitAsync(limit.Token);
        using var release = new ManualResetEventSlim();
        using var hold = stop.Token.Register(() => release.Wait(limit.Token));
        var cancel = stop.CancelAsync();
        try
        {
            pending.SetResult(success ? new(new(DateTime.UnixEpoch, 70, 2, 4, 3), null) : ProbeResult.Failed(ProbeFailure.Transport));
            await hub.DrainAsync().WaitAsync(limit.Token);
        }
        finally
        {
            release.Set();
            await cancel;
        }
        Assert.Equal(1, calls);
        Assert.Equal("online", hub.Connection(printer).State);
        Assert.False(client.Queue.Reader.TryPeek(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_subscribers_distinguish_failed_probes_from_superseded_jobs_and_recover(bool failedProbe)
    {
        var status = new PrintStatus("RUNNING", "pair", 30, 1, 4, 5, null, null, "701", true)
        {
            Job = new("running", 1, [], null, null)
        };
        var sample = fresh with { Job = new(status, "current") };
        await ReadAsync(sample);
        var second = new Subscriber();
        Subscriber[] subscribers = [client, second];
        foreach (var peer in subscribers)
        {
            hub.Apply(peer, new("subscribe", "1", SubId: "both", Topics: ["printer.connection", "printer.progress", "printer.job"]));
            Assert.Equal("subscribed", Next(peer).Type);
            var initial = Next(peer);
            Assert.Equal("snapshot", initial.Type);
            Assert.Equal("current", initial.Data!["job"]!.Value.GetProperty("jobId").GetString());
        }

        await ReadAsync(failedProbe ? ProbeResult.Failed(ProbeFailure.Unknown)
            : sample with { Job = new(status, new JobTracking(null, JobDisposition.Rejected)) });
        foreach (var peer in subscribers)
        {
            var lost = Next(peer);
            Assert.Null(lost.Data!["job"]);
            Assert.Null(lost.Data["progress"]);
            if (failedProbe)
            {
                var connection = lost.Data["connection"]!.Value;
                Assert.Equal("error", connection.GetProperty("state").GetString());
                Assert.Equal("unknown", connection.GetProperty("error").GetProperty("code").GetString());
            }
            else
            {
                Assert.False(lost.Data.ContainsKey("connection"));
                Assert.Equal("online", hub.Connection(printer).State);
            }
        }
        if (failedProbe)
        {
            clock.Advance(27);
            await ReadAsync(sample);
            Assert.All(subscribers, peer => Assert.False(peer.Queue.Reader.TryPeek(out _)));
        }
        await ReadAsync(sample with { Progress = fresh.Progress! with { Percent = 64 } });
        foreach (var peer in subscribers)
        {
            var recovery = Next(peer);
            Assert.Equal("snapshot", recovery.Type);
            Assert.Equal("online", recovery.Data!["connection"]!.Value.GetProperty("state").GetString());
            Assert.Equal("current", recovery.Data["job"]!.Value.GetProperty("jobId").GetString());
            Assert.Equal(64, recovery.Data["progress"]!.Value.GetProperty("percent").GetInt32());
        }
    }

    private Task ReadAsync(ProbeResult result)
    {
        clock.Advance(2);
        hub.Poll((_, _) => Task.FromResult(result), CancellationToken.None);
        return hub.DrainAsync();
    }

    private void Subscribe()
    {
        hub.Apply(client, new("subscribe", "1", SubId: "both", Topics: ["printer.connection", "printer.progress"]));
        Assert.Equal("subscribed", Next(client).Type);
    }

    private Frame AssertState(string type, string state)
    {
        var frame = Next(client);
        Assert.Equal(type, frame.Type);
        var reading = frame.Data!["connection"]!.Value;
        Assert.Equal(state, reading.GetProperty("state").GetString());
        if (state != "error") Assert.Equal(JsonValueKind.Null, reading.GetProperty("error").ValueKind);
        return frame;
    }

    private static Frame Next(Subscriber subscriber)
    {
        Assert.True(subscriber.Queue.Reader.TryRead(out var frame));
        return frame;
    }
}
