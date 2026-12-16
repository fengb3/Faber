using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Faber.Registry;
using Faber.Serve;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using IPAddress = System.Net.IPAddress;

namespace Faber.Tests;

public sealed class EventSocketTests : IAsyncLifetime, IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-events-");
    private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
    private readonly TestClock clock = new();
    private readonly StateHub hub;
    private RegisteredPrinter[] printers = [];
    private readonly RegisteredPrinter desk = new(Guid.NewGuid(), "desk", "moonraker", "lan", "127.0.0.1", null);
    private readonly ClientGrants grants;
    private readonly WebApplication app;
    private readonly Authorization phone;
    private readonly TaskCompletionSource blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public EventSocketTests()
    {
        hub = new(() => printers, clock);
        grants = new(home.FullName, TimeProvider.System);
        phone = Pair("phone");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
            KeepAliveTimeout = TimeSpan.FromSeconds(10)
        });
        app.Run(context =>
        {
            if (context.Request.Path == "/blocked")
                context.Features.Set<IHttpWebSocketFeature>(new BlockedWrites(context.Features.Get<IHttpWebSocketFeature>()!, blocked));
            return new EventSocket(hub, grants).RunAsync(context, app.Lifetime.ApplicationStopping);
        });
    }

    public Task InitializeAsync() => app.StartAsync(limit.Token);

    public async Task DisposeAsync()
    {
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
        home.Delete(recursive: true);
    }

    public void Dispose() => limit.Dispose();

    [Theory]
    [InlineData(null)]
    [InlineData("{\"op\":\"subscribe\",\"requestId\":\"1\"}")]
    [InlineData("{\"op\":\"auth\",\"requestId\":\"1\",\"accessToken\":\"wrong\"}")]
    public async Task Missing_late_or_incorrect_authentication_ends_with_policy_close(string? command)
    {
        using var socket = await ConnectAsync();
        if (command is not null) await SendAsync(socket, command);
        await ExpectPolicyCloseAsync(socket);
    }

    [Fact]
    public async Task Undecodable_request_id_is_local_to_the_command()
    {
        using var socket = await ConnectAsync();
        await SubscribeAsync(socket, phone);
        await PublishAsync(30);
        await ReadAsync(socket, "snapshot");
        await SendAsync(socket, """{"op":"unsubscribe","requestId":"\uD800","subId":"x"}""");
        var error = await ReadAsync(socket, "error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("requestId", out _));
        await PublishAsync(31);
        Assert.Equal(31, await ReadPercentAsync(socket, "update"));
    }

    [Fact]
    public async Task Undecodable_auth_request_id_ends_with_policy_close()
    {
        using var socket = await ConnectAsync();
        await SendAsync(socket, $$"""{"op":"auth","requestId":"\uD800","accessToken":"{{phone.AccessToken}}"}""");
        await ExpectPolicyCloseAsync(socket);
    }

    [Theory]
    [InlineData(false, 16384)]
    [InlineData(true, 16384)]
    [InlineData(false, 16385)]
    [InlineData(true, 16385)]
    public async Task Text_limit_counts_payload_bytes_across_fragments_including_empty_fin(bool fragmented, int length)
    {
        using var socket = await ConnectAsync();
        await AuthenticateAsync(socket, phone);
        await ReadAsync(socket, "ready");
        const string subscribe = """{"op":"subscribe","requestId":"2","subId":"x","topics":["printer.progress"]}""";
        string message = subscribe.PadRight(length);
        if (fragmented)
        {
            await SendAsync(socket, message[..8192], false);
            await SendAsync(socket, message[8192..16384], false);
            await SendAsync(socket, message[16384..]);
        }
        else
        {
            await SendAsync(socket, message);
        }
        if (length == 16384)
        {
            await ReadAsync(socket, "subscribed");
            await PublishAsync(30);
            Assert.Equal(30, await ReadPercentAsync(socket, "snapshot"));
        }
        else
        {
            await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
                await socket.ReceiveAsync(new byte[256].AsMemory(), limit.Token));
        }
    }

    [Fact]
    public async Task Fragmented_auth_and_bad_commands_do_not_leak_secrets_or_cancel_valid_subscription()
    {
        using var socket = await ConnectAsync();
        await SubscribeAsync(socket, phone);
        foreach (var invalid in new[]
        {
            "{",
            """{"op":"subscribe","requestId":"bad","subId":"x","topics":["printer.progress"],"printerIds":null}""",
            """{"op":"subscribe","requestId":"bad","subId":"x","topics":["printer.progress"],"op":"subscribe"}""",
            """{"op":"subscribe","requestId":"bad","subId":"x","topics":["private-secret"]}"""
        })
        {
            await SendAsync(socket, invalid);
            var error = await ReadAsync(socket, "error");
            if (invalid != "{") Assert.Equal("bad", error.GetProperty("requestId").GetString());
            Assert.DoesNotContain("private-secret", error.GetRawText(), StringComparison.Ordinal);
        }
        await PublishAsync(30);
        await ReadAsync(socket, "snapshot");
        await SendAsync(socket, """{"op":"unsubscribe","requestId":"3","subId":"x"}""");
        await ReadAsync(socket, "unsubscribed");
        await PublishAsync(31);
        await SendAsync(socket, """{"op":"unsubscribe","requestId":"4","subId":"x"}""");
        Assert.Equal("4", (await ReadAsync(socket, "error")).GetProperty("requestId").GetString());
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token);
    }

    [Fact]
    public async Task Filtered_client_joining_an_inflight_read_gets_the_selected_snapshot_then_the_update()
    {
        using var a = await ConnectAsync();
        using var b = await ConnectAsync();
        await SubscribeAsync(a, phone);
        await PublishAsync(10);
        await ReadAsync(a, "snapshot");
        var other = desk with { Id = Guid.NewGuid() };
        var pending = new TaskCompletionSource<ProgressReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Poll([desk, other], (p, ct) => p.Id == desk.Id ? pending.Task.WaitAsync(ct)
            : Task.FromResult<ProgressReading?>(new(DateTime.UtcNow, 90, 10, 12, null)), limit.Token);
        Assert.Equal(90, await ReadPercentAsync(a, "snapshot"));
        await AuthenticateAsync(b, Pair("filtered"));
        await ReadAsync(b, "ready");
        await SendAsync(b, $$"""{"op":"subscribe","requestId":"2","subId":"x","printerIds":["{{desk.Id}}"],"topics":["printer.progress"]}""");
        await ReadAsync(b, "subscribed");
        pending.SetResult(new(DateTime.UtcNow, 12, 7, 20, null));
        await hub.DrainAsync();
        Assert.Equal(10, await ReadPercentAsync(b, "snapshot"));
        Assert.Equal(12, await ReadPercentAsync(b, "update"));
        Assert.Equal(12, await ReadPercentAsync(a, "update"));
    }

    [Fact]
    public async Task Mixed_and_connection_only_subscriptions_clear_after_one_removal_and_follow_new_id()
    {
        using var socket = await ConnectAsync();
        await AuthenticateAsync(socket, phone);
        await ReadAsync(socket, "ready");
        await PublishAsync(20);
        await SendAsync(socket, """{"op":"subscribe","requestId":"1","subId":"both","topics":["printer.connection","printer.progress"]}""");
        await ReadAsync(socket, "subscribed");
        var data = (await ReadAsync(socket, "snapshot")).GetProperty("data");
        Assert.Equal("online", data.GetProperty("connection").GetProperty("state").GetString());
        Assert.Equal(20, data.GetProperty("progress").GetProperty("percent").GetInt32());
        await SendAsync(socket, """{"op":"subscribe","requestId":"2","subId":"link","topics":["printer.connection"]}""");
        await ReadAsync(socket, "subscribed");
        Assert.Equal("connection", Assert.Single((await ReadAsync(socket, "snapshot")).GetProperty("data").EnumerateObject()).Name);
        await PublishAsync(25);
        Assert.Equal("progress", Assert.Single((await ReadAsync(socket, "update")).GetProperty("data").EnumerateObject()).Name);

        var replacement = desk with { Id = Guid.NewGuid() };
        Poll([replacement], (_, _) => Task.FromResult<ProgressReading?>(new(DateTime.UtcNow, 10, 1, 10, null)), limit.Token);
        await hub.DrainAsync();
        for (int i = 0; i < 2; i++)
        {
            var removed = await ReadAsync(socket, "snapshot");
            Assert.Equal(desk.Id, removed.GetProperty("printerId").GetGuid());
            Assert.Empty(removed.GetProperty("data").EnumerateObject());
        }
        foreach (string expected in new[] { "unknown", "online" })
        {
            for (int i = 0; i < 2; i++)
            {
                var added = await ReadAsync(socket, "snapshot");
                Assert.Equal(replacement.Id, added.GetProperty("printerId").GetGuid());
                Assert.Equal(expected, added.GetProperty("data").GetProperty("connection").GetProperty("state").GetString());
            }
        }
    }

    [Fact]
    public async Task A_stalled_outbound_queue_does_not_block_a_live_socket()
    {
        // Hold one subscriber's writer still instead of depending on OS TCP buffer sizes.
        var stalled = new Subscriber();
        hub.Apply(stalled, new("subscribe", "1", SubId: "slow", Topics: ["printer.progress"]));
        using var socket = await ConnectAsync();
        await SubscribeAsync(socket, phone);
        for (int i = 0; i < 70; i++)
        {
            await PublishAsync(i);
            Assert.Equal(i, await ReadPercentAsync(socket, i == 0 ? "snapshot" : "update"));
        }
        Assert.True(stalled.Overflow.Task.IsCompletedSuccessfully);
        Assert.Equal(64, stalled.Queue.Reader.Count);
        hub.Disconnect(stalled);
        await PublishAsync(75);
        Assert.Equal(75, await ReadPercentAsync(socket, "update"));
    }

    [Fact]
    public async Task Overflow_ends_a_blocked_socket_without_cancelling_the_shared_read()
    {
        using var slow = await ConnectAsync("/blocked");
        await SubscribeAsync(slow, phone);
        await PublishAsync(30);
        await blocked.Task.WaitAsync(limit.Token);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Poll([desk], async (_, token) =>
        {
            started.SetResult(token);
            await release.Task.WaitAsync(token);
            return new(DateTime.UtcNow, 80, 6, 20, null);
        }, limit.Token);
        var reading = await started.Task.WaitAsync(limit.Token);

        // Hold the snapshot write, then fill all 64 pending slots with command errors.
        for (int i = 0; i < 65; i++) await SendAsync(slow, "{}");
        await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
            await slow.ReceiveAsync(new byte[256].AsMemory(), limit.Token));
        Assert.False(reading.IsCancellationRequested);
        release.SetResult();
        await hub.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5), limit.Token);
        using var replacement = await ConnectAsync();
        await SubscribeAsync(replacement, phone);
        await PublishAsync(80);
        Assert.Equal(80, await ReadPercentAsync(replacement, "snapshot"));
    }

    [Fact]
    public async Task Disconnect_reconnect_and_live_revocation_are_isolated_by_grant()
    {
        using var a = await ConnectAsync();
        using var b = await ConnectAsync();
        await SubscribeAsync(a, phone);
        await SubscribeAsync(b, Pair("tablet"));
        await PublishAsync(30);
        Assert.Equal(await ReadPercentAsync(a, "snapshot"), await ReadPercentAsync(b, "snapshot"));
        await a.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token);
        await PublishAsync(65);
        Assert.Equal(65, await ReadPercentAsync(b, "update"));

        using var back = await ConnectAsync();
        await SubscribeAsync(back, phone);
        Assert.Equal(65, await ReadPercentAsync(back, "snapshot"));
        Assert.True(grants.Revoke(phone.ClientId));
        await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
            await back.ReceiveAsync(new byte[256].AsMemory(), limit.Token));
        using var revoked = await ConnectAsync();
        await AuthenticateAsync(revoked, phone);
        await ExpectPolicyCloseAsync(revoked);
        await PublishAsync(68);
        Assert.Equal(68, await ReadPercentAsync(b, "update"));
    }

    [Fact]
    public async Task Job_only_peers_share_reading_recover_and_revoke_independently()
    {
        printers = [desk];
        using var a = await ConnectAsync();
        using var b = await ConnectAsync();
        int reads = 0;
        string taskId = "71";
        string jobId = "job-a";
        async Task SampleAsync(string phase, bool fail = false, int? plate = 1)
        {
            clock.Advance(2);
            hub.Poll((_, _) =>
            {
                Interlocked.Increment(ref reads);
                if (fail) return Task.FromResult(ProbeResult.Failed(Sdk.ProbeFailure.Transport));
                return Task.FromResult(
                    new ProbeResult(new(DateTime.UtcNow, 100, 1, 1, 0), null,
                        new(new(phase, "part", 100, 1, 1, 0, null, null, taskId, phase != "ended")
                        {
                            Job = new(phase, plate, [], null, phase == "ended" ? "finish" : null)
                        }, phase == "ended" ? null : jobId)));
            }, limit.Token);
            await hub.DrainAsync();
        }

        await JoinJobAsync(a, phone);
        await JoinJobAsync(b, Pair("tablet"));
        await SampleAsync("running");
        Assert.Equal(1, reads);
        foreach (var socket in new[] { a, b })
        {
            var data = (await ReadAsync(socket, "snapshot")).GetProperty("data");
            Assert.Equal("running", Assert.Single(data.EnumerateObject()).Value.GetProperty("phase").GetString());
        }
        await SampleAsync("running");
        await SampleAsync("paused", plate: null);
        foreach (var socket in new[] { a, b })
            Assert.Equal("paused", (await ReadAsync(socket, "update")).GetProperty("data").GetProperty("job").GetProperty("phase").GetString());
        await SampleAsync("ended", plate: 2);
        await VerifyConflictAsync(a, b);
        taskId = "72";
        jobId = "job-b";
        await SampleAsync("running");
        foreach (var socket in new[] { a, b })
            Assert.Equal("job-b", (await ReadAsync(socket, "update")).GetProperty("data").GetProperty("job").GetProperty("jobId").GetString());
        Assert.Equal(5, reads);
        Assert.True(grants.Revoke(phone.ClientId));
        await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
            await a.ReceiveAsync(new byte[256].AsMemory(), limit.Token));
        await SampleAsync("", fail: true);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(b, "update")).GetProperty("data").GetProperty("job").ValueKind);
        await SampleAsync("ended");
        var end = (await ReadAsync(b, "snapshot")).GetProperty("data").GetProperty("job");
        Assert.Equal("completed", end.GetProperty("result").GetString());
        Assert.Equal("job-b", end.GetProperty("jobId").GetString());
    }

    private async Task VerifyConflictAsync(ClientWebSocket a, ClientWebSocket b)
    {
        foreach (var socket in new[] { a, b })
        {
            var conflict = (await ReadAsync(socket, "update")).GetProperty("data").GetProperty("job");
            Assert.Null(conflict.GetProperty("result").GetString());
            Assert.Null(conflict.GetProperty("jobId").GetString());
        }
    }

    private async Task JoinJobAsync(ClientWebSocket socket, Authorization grant)
    {
        await AuthenticateAsync(socket, grant);
        await ReadAsync(socket, "ready");
        await SendAsync(socket, """{"op":"subscribe","requestId":"2","subId":"j","topics":["printer.job"]}""");
        await ReadAsync(socket, "subscribed");
    }

    private Authorization Pair(string name) => grants.Exchange(grants.Issue(name).Code, out _)!;

    private async Task<ClientWebSocket> ConnectAsync(string path = "/api/v1/events")
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        var url = new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = path };
        await socket.ConnectAsync(url.Uri, limit.Token);
        return socket;
    }

    private async Task ExpectPolicyCloseAsync(ClientWebSocket socket)
    {
        var message = await socket.ReceiveAsync(new byte[256].AsMemory(), limit.Token);
        Assert.Equal(WebSocketMessageType.Close, message.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.CloseStatus);
    }

    private async Task AuthenticateAsync(ClientWebSocket socket, Authorization auth)
    {
        await SendAsync(socket, """{"op":"auth","requestId":"1","accessToken":""", false);
        await SendAsync(socket, "\"" + auth.AccessToken + "\"}");
    }

    private async Task SubscribeAsync(ClientWebSocket socket, Authorization auth)
    {
        await AuthenticateAsync(socket, auth);
        Assert.Equal(auth.ClientId, (await ReadAsync(socket, "ready")).GetProperty("clientId").GetGuid());
        await SendAsync(socket, """{"op":"subscribe","requestId":"2","subId":"x","topics":["printer.progress"]}""");
        await ReadAsync(socket, "subscribed");
    }

    private ValueTask SendAsync(ClientWebSocket socket, string json, bool end = true) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, end, limit.Token);

    private async Task<JsonElement> ReadAsync(ClientWebSocket socket, string expected)
    {
        byte[] bytes = new byte[4096];
        var result = await socket.ReceiveAsync(bytes.AsMemory(), limit.Token);
        Assert.True(result.EndOfMessage);
        string json = Encoding.UTF8.GetString(bytes, 0, result.Count);
        Assert.DoesNotContain(phone.AccessToken, json, StringComparison.Ordinal);
        var frame = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(expected, frame.GetProperty("type").GetString());
        return frame;
    }

    private async Task<int> ReadPercentAsync(ClientWebSocket socket, string expected) =>
        (await ReadAsync(socket, expected)).GetProperty("data").GetProperty("progress").GetProperty("percent").GetInt32();

    private Task PublishAsync(int percent)
    {
        Poll([desk], (_, _) => Task.FromResult<ProgressReading?>(new(DateTime.UtcNow, percent, 6, 20, null)), limit.Token);
        return hub.DrainAsync();
    }

    // Stall only the outbound data path after authentication and subscription.
    // The real Kestrel receive loop and EventSocket teardown still run.
    private sealed class BlockedWrites(IHttpWebSocketFeature inner, TaskCompletionSource started) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => inner.IsWebSocketRequest;
        public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) =>
            new SlowSocket(await inner.AcceptAsync(context), started);
    }

    private sealed class SlowSocket(WebSocket inner, TaskCompletionSource started) : WebSocket
    {
        private int writes;
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => inner.CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken)
        {
            if (++writes <= 2) return inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
            started.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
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
