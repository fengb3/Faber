using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Faber.Registry;
using Faber.Serve;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using IPAddress = System.Net.IPAddress;

namespace Faber.Tests;

public sealed class EventSocketTests : IAsyncLifetime, IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-events-");
    private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
    private readonly StateHub hub = new();
    private readonly RegisteredPrinter desk = new(Guid.NewGuid(), "desk", "moonraker", "lan", "127.0.0.1", null);
    private readonly ClientGrants grants;
    private readonly WebApplication app;
    private readonly Authorization phone;

    public EventSocketTests()
    {
        grants = new(home.FullName, TimeProvider.System);
        phone = Pair("phone");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        app = builder.Build();
        app.UseWebSockets();
        app.Run(context => new EventSocket(hub, grants).RunAsync(context, app.Lifetime.ApplicationStopping));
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
        hub.Poll([desk, other], (p, ct) => p.Id == desk.Id ? pending.Task.WaitAsync(ct)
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

    private Authorization Pair(string name) => grants.Exchange(grants.Issue(name).Code, out _)!;

    private async Task<ClientWebSocket> ConnectAsync()
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        var url = new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = "/api/v1/events" };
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
        hub.Poll([desk], (_, _) => Task.FromResult<ProgressReading?>(new(DateTime.UtcNow, percent, 6, 20, null)), limit.Token);
        return hub.DrainAsync();
    }
}
