using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SuperCli;

namespace Faber.Tests;

public sealed class CameraHttpTests : IAsyncLifetime, IDisposable
{
    private const string Key = "fixture/lan";
    private const string HostOrigin = "http://127.0.0.1:9000";
    private static readonly byte[] Picture = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 0xff, 0, 0x80];
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-media-");
    private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(20));
    private readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 });
    private readonly CliApplication cli;
    private readonly SuperCli.Plugins.PluginServiceScope scope;
    private readonly WebApplication app;
    private readonly PrinterRegistry registry;
    private readonly RegisteredPrinter printer;
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PrinterApi api;
    private TaskCompletionSource? recovery;
    private TaskCompletionSource? finishClosing;
    private readonly TaskCompletionSource closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource streaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int percent;
    private int starts;
    private int active;
    private int snapshots;
    private int interrupt;
    private int snapshotChangesTarget;
    private int failSnapshot;

    public CameraHttpTests()
    {
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { Key }));
        builder.Services.AddScoped(sp => new PrinterRegistry(home.FullName, null, sp.GetRequiredService<PrinterDrivers>()));
        builder.Services.AddKeyedSingleton<IPrinterDriver>(Key, new Reader(this));
        builder.Services.AddKeyedScoped<IPrinterCameraStreamDriver>(Key, (_, _) => new Camera(this));
        cli = PrinterApplication.Build(builder);
        scope = cli.CreateAsyncScope();
        registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        printer = registry.Add("bench", "fixture", "lan", "127.0.0.1", null);
        var web = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        web.Logging.ClearProviders();
        web.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        app = web.Build();
        app.UseWebSockets();
        api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            DashboardAccess.Local, app.Lifetime.ApplicationStopping, new(HostOrigin));
        app.Run(api.HandleAsync);
    }

    public async Task InitializeAsync()
    {
        await app.StartAsync(limit.Token);
        client.BaseAddress = new Uri($"{app.Urls.Single()}/api/v1/printers/{printer.Id}/");
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
        await scope.DisposeAsync();
        await cli.DisposeAsync();
        home.Delete(recursive: true);
    }

    public void Dispose()
    {
        client.Dispose();
        limit.Dispose();
    }

    [Theory]
    [InlineData("cameras/4/snapshot", false, 403)]
    [InlineData("cameras/4/live", false, 403)]
    [InlineData("cameras/4/live?token=bad", true, 400)]
    [InlineData("cameras/4/snapshot?token=bad", true, 400)]
    [InlineData("cameras/4/unknown", true, 404)]
    public async Task Invalid_access_never_opens_the_camera(string path, bool trusted, int expected)
    {
        using var response = await GetAsync(path, trusted ? HostOrigin : "https://other.example");
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(0, starts);
        Assert.Equal(0, snapshots);
    }

    [Fact]
    public async Task Snapshots_request_fresh_keyframes_and_discard_a_changed_target_or_lens()
    {
        for (int i = 0; i < 2; i++)
        {
            using var response = await GetAsync("cameras/4/snapshot");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("video/h264", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(Picture, await response.Content.ReadAsByteArrayAsync(limit.Token));
        }
        Assert.Equal(2, snapshots);
        using var wrong = await GetAsync("cameras/5/snapshot");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, wrong.StatusCode);
        Interlocked.Exchange(ref snapshotChangesTarget, 1);
        using var stale = await GetAsync("cameras/4/snapshot");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stale.StatusCode);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task Failed_second_snapshot_is_not_cached_or_retried_and_later_read_is_fresh()
    {
        using var first = await GetAsync("cameras/4/snapshot");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Interlocked.Exchange(ref failSnapshot, 1);
        using var second = await GetAsync("cameras/4/snapshot");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(2, snapshots);
        Assert.DoesNotContain("private diagnostic", await second.Content.ReadAsStringAsync(limit.Token), StringComparison.Ordinal);
        using var fresh = await GetAsync("cameras/4/snapshot");
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(Picture, await fresh.Content.ReadAsByteArrayAsync(limit.Token));
        Assert.Equal(3, snapshots);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task Returning_to_snapshot_waits_for_the_final_live_reader_to_release_the_lens()
    {
        finishClosing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = new CameraRelay(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(), limit.Token);
        var live = relay.WatchAsync(printer, "cameras/4", _ => streaming.Task.WaitAsync(limit.Token), limit.Token);
        await closing.Task.WaitAsync(limit.Token);
        var still = relay.SnapshotAsync(printer, "cameras/4", limit.Token);
        try
        {
            Assert.False(still.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref snapshots));
        }
        finally
        {
            finishClosing.SetResult();
        }
        Assert.True(await live);
        Assert.Equal(Picture, (await still).Bytes);
        Assert.Equal(1, Volatile.Read(ref snapshots));
        Assert.Equal(0, Volatile.Read(ref active));
    }

    [Fact]
    public async Task Live_shares_one_capture_recovers_independently_and_releases_after_last_client()
    {
        using var first = await GetAsync("cameras/4/live");
        using var second = await GetAsync("cameras/4/live");
        Assert.Equal("multipart/mixed", first.Content.Headers.ContentType?.MediaType);
        Assert.Equal("key", await ReadPartAsync(first));
        Assert.Equal("key", await ReadPartAsync(second));
        Assert.Equal(1, Volatile.Read(ref starts));
        first.Dispose();
        Interlocked.Exchange(ref interrupt, 1);
        while (await ReadPartAsync(second) != "reconnecting") limit.Token.ThrowIfCancellationRequested();
        using var status = await GetAsync("status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal("key", await ReadPartAsync(second));
        Assert.Equal(2, Volatile.Read(ref starts));
        second.Dispose();
        await released.Task.WaitAsync(limit.Token);
        Assert.Equal(0, Volatile.Read(ref active));
    }

    [Fact]
    public async Task Progress_subscription_keeps_updating_during_media_outage()
    {
        recovery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var monitor = api.MonitorAsync(stop.Token);
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        try
        {
            var uri = new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = "/api/v1/events" };
            await socket.ConnectAsync(uri.Uri, limit.Token);
            await ReceiveAsync(socket, "ready");
            await SendAsync(socket, """{"op":"subscribe","requestId":"2","subId":"s","topics":["printer.progress"]}""");
            await ReceiveAsync(socket, "subscribed");
            await ReceiveAsync(socket, "snapshot");
            using var live = await GetAsync("cameras/4/live");
            Assert.Equal("key", await ReadPartAsync(live));
            Interlocked.Exchange(ref interrupt, 1);
            while (await ReadPartAsync(live) != "reconnecting") limit.Token.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref percent, 52);
            var update = await ReceiveAsync(socket, "update");
            Assert.Equal(52, update.GetProperty("data").GetProperty("progress").GetProperty("percent").GetInt32());
            recovery.SetResult();
            Assert.Equal("key", await ReadPartAsync(live));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor);
        }
    }

    private ValueTask SendAsync(ClientWebSocket socket, string message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, limit.Token);

    [Fact]
    public async Task Closing_one_dashboard_preserves_other_state_and_media()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var monitor = api.MonitorAsync(stop.Token);
        try
        {
            using var first = await SubscribeFromHostAsync();
            using var second = await SubscribeFromHostAsync();
            using var media = await GetAsync("cameras/4/live");
            using var otherMedia = await GetAsync("cameras/4/live");
            Assert.Equal("key", await ReadPartAsync(media));
            Assert.Equal("key", await ReadPartAsync(otherMedia));
            media.Dispose();
            first.Abort();
            Interlocked.Exchange(ref percent, 63);
            var update = await ReceiveAsync(second, "update");
            Assert.Equal(63, update.GetProperty("data").GetProperty("progress").GetProperty("percent").GetInt32());
            Assert.Equal("key", await ReadPartAsync(otherMedia));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor);
        }
    }

    private async Task<ClientWebSocket> SubscribeFromHostAsync()
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Origin", HostOrigin);
            var uri = new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = "/api/v1/events" };
            await socket.ConnectAsync(uri.Uri, limit.Token);
            await ReceiveAsync(socket, "ready");
            await SendAsync(socket, """{"op":"subscribe","requestId":"2","subId":"s","topics":["printer.progress"]}""");
            await ReceiveAsync(socket, "subscribed");
            await ReceiveAsync(socket, "snapshot");
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, string type)
    {
        byte[] buffer = new byte[4096];
        var result = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
        Assert.True(result.EndOfMessage);
        using var json = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
        Assert.Equal(type, json.RootElement.GetProperty("type").GetString());
        return json.RootElement.Clone();
    }

    [Fact]
    public void Blocked_viewer_is_disconnected_without_dropping_deltas_for_another_viewer()
    {
        var slow = new CameraViewer();
        var fast = new CameraViewer();
        var key = new MediaFrame(Picture, "test", true);
        var delta = key with { Key = false };
        Assert.True(slow.Offer(delta));
        Assert.False(slow.Frames.Reader.TryPeek(out _));
        for (int i = 0; i < 9; i++)
        {
            var frame = i == 0 ? key : delta;
            Assert.Equal(i < 8, slow.Offer(frame));
            Assert.True(fast.Offer(frame));
            Assert.True(fast.Frames.Reader.TryRead(out var read));
            Assert.Same(frame, read);
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string origin = HostOrigin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(client.BaseAddress!, path));
        request.Headers.Add("Origin", origin);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
    }

    private async Task<string> ReadPartAsync(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        var header = new List<byte>();
        var one = new byte[1];
        do
        {
            await stream.ReadExactlyAsync(one, limit.Token);
            header.Add(one[0]);
            Assert.True(header.Count < 512);
        }
        while (header.Count < 4 || !header.TakeLast(4).SequenceEqual("\r\n\r\n"u8.ToArray()));
        string text = Encoding.ASCII.GetString(header.ToArray());
        int length = int.Parse(text.Split("Content-Length: ")[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var body = new byte[length + 2];
        await stream.ReadExactlyAsync(body, limit.Token);
        if (text.Contains("application/json", StringComparison.Ordinal))
        {
            Assert.Equal("{\"state\":\"reconnecting\"}\r\n", Encoding.ASCII.GetString(body));
            return "reconnecting";
        }
        Assert.Equal(Picture, body[..^2]);
        Assert.Contains("X-Frame-Type: key", text, StringComparison.Ordinal);
        return "key";
    }

    [Fact]
    public void Keyframes_reuse_current_parameters_but_recovery_must_supply_its_own()
    {
        const string lens = "cameras/4";
        static CameraStreamFrame Frame(string hex, bool key = true) => new(lens, "2026-12-16T12:00:00.0000000+00:00",
            "h264-annex-b", key, Convert.ToBase64String(Convert.FromHexString(hex)));
        var parameters = new CameraParameters();
        parameters.Decode(Frame("000001670100000168020000016588"), lens);
        parameters.Decode(Frame("00000168030000014180", false), lens);
        var key = Frame("00000109100000016588");
        Assert.Equal("0000010910000001670100000168030000016588", Convert.ToHexString(parameters.Decode(key, lens)));
        var sequenceOnly = Frame("00000167040000016588");
        Assert.Equal("000001670400000168030000016588", Convert.ToHexString(parameters.Decode(sequenceOnly, lens)));
        var pictureOnly = Frame("00000168050000016588");
        Assert.Equal("000001670400000168050000016588", Convert.ToHexString(parameters.Decode(pictureOnly, lens)));
        Assert.Throws<IOException>(() => new CameraParameters().Decode(key, lens));
    }

    private sealed class Reader(CameraHttpTests owner) : IPrinterDriver
    {
        public CredentialInput? CredentialInput => null;
        public ConnectionCheck CheckConnection(PrinterConnection connection) => new(null, null);
        public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
        {
            var snapshot = new SnapshotBuilder("2026-01-01T00:00:00.0000000+00:00");
            snapshot.SetCoverage("status", "complete");
            snapshot.Root.Add(FaberComponents.PrintStatus, new("RUNNING", null, Volatile.Read(ref owner.percent), null, null, null, null, null));
            return Task.FromResult(snapshot.Build());
        }
    }

    private sealed class Camera(CameraHttpTests owner) : IPrinterCameraStreamDriver, IDisposable
    {
        private bool started;

        public Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token)
        {
            Interlocked.Increment(ref owner.snapshots);
            if (Interlocked.Exchange(ref owner.failSnapshot, 0) != 0) throw new IOException("private diagnostic");
            if (Volatile.Read(ref owner.snapshotChangesTarget) != 0)
                owner.registry.SetConnection("bench", "lan", "127.0.0.2", null);
            return Task.FromResult(Frame());
        }

        public async Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token)
        {
            bool first = !started;
            if (!started)
            {
                started = true;
                Interlocked.Increment(ref owner.starts);
                Interlocked.Increment(ref owner.active);
            }
            if (Volatile.Read(ref owner.starts) > 1 && owner.recovery is { } pending)
                await pending.Task.WaitAsync(token);
            if (!first && owner.finishClosing is { } finish)
            {
                owner.streaming.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    owner.closing.TrySetResult();
                    await finish.Task.WaitAsync(owner.limit.Token);
                }
            }
            await Task.Delay(40, token);
            if (Interlocked.Exchange(ref owner.interrupt, 0) != 0) throw new IOException("private diagnostic");
            return first ? Frame() : Frame() with { DataBase64 = Convert.ToBase64String(Picture[10..]) };
        }

        private static CameraStreamFrame Frame() => new("cameras/4", "2026-12-16T12:00:00.0000000+00:00",
            "h264-annex-b", true, Convert.ToBase64String(Picture));

        public void Dispose()
        {
            if (started && Interlocked.Decrement(ref owner.active) == 0 && Volatile.Read(ref owner.starts) > 1)
                owner.released.TrySetResult();
        }
    }
}
