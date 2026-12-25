using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Faber.Registry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using SuperCli.Attributes;

namespace Faber.Serve;

/// <summary>运行只读 HTTP 服务，默认仅限本机。共享需 --host 和 --share-lan。直接执行 faber serve 在后台启动，--foreground 在前台启动。</summary>
[Command("serve")]
internal partial class ServeCommands(PrinterRegistry registry, PrinterSession session)
{
    private const string ChildId = "FABER_SERVE_CHILD";
    private readonly ServiceControl control = new();

    /// <summary>启动服务。也可直接使用 faber serve [--foreground] [--host IP] [--port 端口] [--share-lan 受信网段]。</summary>
    /// <param name="foreground">在当前终端运行，按 Ctrl+C 停止。</param>
    /// <param name="host">本机监听 IP，默认 127.0.0.1。</param>
    /// <param name="port">监听端口，默认 8787。</param>
    /// <param name="shareLan">向指定受信网段直接共享全部只读数据和相机，例如 192.168.1.0/24，须配合 --host 私有 IPv4。</param>
    [Command("start")]
    public Task<int> Start(CancellationToken cancellationToken, bool foreground = false, string host = "127.0.0.1", int port = 8787,
        string? shareLan = null) =>
        ExecuteAsync(async () =>
        {
            if (!IPAddress.TryParse(host, out var ip) || ip.IsIPv4MappedToIPv6 || port is < 1 or > 65535)
                throw new ArgumentException("请指定有效的监听 IP 和 1 至 65535 的端口。");
            var access = DashboardAccess.ForListener(ip, shareLan);
            if (foreground) await RunAsync(ip, port, shareLan, access, cancellationToken);
            else await LaunchAsync(ip, port, shareLan, cancellationToken);
        });

    /// <summary>查询服务的运行状态和监听地址。</summary>
    [Command("status")]
    public Task<int> Status(CancellationToken cancellationToken) => SendAsync(new("status"), cancellationToken);

    /// <summary>停止当前目录对应的服务。</summary>
    [Command("stop")]
    public Task<int> Stop(CancellationToken cancellationToken) => SendAsync(new("stop"), cancellationToken);

    /// <summary>重启并重新校验共享范围，旧版无网段时回到本机，未运行时使用默认地址。</summary>
    [Command("restart")]
    public Task<int> Restart(CancellationToken cancellationToken) => ExecuteAsync(async () =>
    {
        string result = await control.SendAsync(new("restart"), cancellationToken);
        var info = JsonSerializer.Deserialize(result, ServiceJson.Default.ServiceInfo) ?? throw new JsonException();
        // A legacy instance could bind a LAN or wildcard address without a trust boundary.
        var ip = IPAddress.Parse(info.Host ?? "127.0.0.1");
        if (info.ShareLan is null && !IPAddress.IsLoopback(ip)) ip = IPAddress.Loopback;
        _ = DashboardAccess.ForListener(ip, info.ShareLan);
        await LaunchAsync(ip, info.Port ?? 8787, info.ShareLan, cancellationToken);
    });

    private Task<int> SendAsync(ControlMessage message, CancellationToken token) =>
        ExecuteAsync(async () => Console.WriteLine(await control.SendAsync(message, token)));

    private static async Task<int> ExecuteAsync(Func<Task> action)
    {
        try
        {
            await action();
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            await Console.Error.WriteLineAsync(ex.Message);
        }
        catch (Exception)
        {
            await Console.Error.WriteLineAsync("服务操作失败。请检查监听地址、端口、服务状态及本机文件权限。");
        }
        return 1;
    }

    private async Task LaunchAsync(IPAddress ip, int port, string? shareLan, CancellationToken token)
    {
        if (!control.Idle()) throw AlreadyRunning();
        Guid id = Guid.NewGuid();
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        foreach (string arg in new[] { "serve", "--foreground", "--host", ip.ToString(), "--port", port.ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(arg);
        if (shareLan is not null)
        {
            start.ArgumentList.Add("--share-lan");
            start.ArgumentList.Add(shareLan);
        }
        start.Environment[ChildId] = id.ToString("N");
        if (OperatingSystem.IsWindows())
        {
            // A launcher can pass inheritable pipes. Even with redirection, CreateProcess would
            // keep their original handles alive and the launcher's reader would never see EOF.
            if (Console.IsInputRedirected) PreventInheritance(-10);
            if (Console.IsOutputRedirected) PreventInheritance(-11);
            if (Console.IsErrorRedirected) PreventInheritance(-12);
        }
        using var process = Process.Start(start) ?? throw new IOException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (control.Instance() != id)
        {
            if (process.HasExited) throw new IOException();
            await Task.Delay(50, limit.Token);
        }
        Console.WriteLine(await control.SendAsync(new("status"), limit.Token));
    }

    private async Task RunAsync(IPAddress ip, int port, string? shareLan, DashboardAccess access, CancellationToken token)
    {
        bool child = Guid.TryParseExact(Environment.GetEnvironmentVariable(ChildId), "N", out Guid id);
        if (child && !OperatingSystem.IsWindows() && CreateSession() < 0) throw new IOException();
        if (!child) id = Guid.NewGuid();
        using var lease = control.TryAcquire() ?? throw AlreadyRunning();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 4096;
            options.Limits.MaxConcurrentConnections = 128;
            options.Limits.MaxConcurrentUpgradedConnections = 128;
            options.Listen(ip, port, listen => listen.Protocols = HttpProtocols.Http1);
            if (shareLan is not null)
                options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
        });
        await using var app = builder.Build();
        var origins = new DashboardOrigins(Environment.GetEnvironmentVariable("FABER_DASHBOARD_TRUSTED_ORIGINS"));
        var api = new PrinterApi(registry, session, access, app.Lifetime.ApplicationStopping, origins);
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
            KeepAliveTimeout = TimeSpan.FromSeconds(10)
        });
        app.Run(api.HandleAsync);
        await app.StartAsync(token);
        var monitor = api.MonitorAsync(app.Lifetime.ApplicationStopping);
        var info = new ServiceInfo(true, ip.ToString(), port, Environment.ProcessId, shareLan);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, app.Lifetime.ApplicationStopping);
        try
        {
            var listening = control.ListenAsync(id, info, stop.Token);
            if (!child) Console.WriteLine(JsonSerializer.Serialize(info, ServiceJson.Default.ServiceInfo));
            await listening;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Foreground cancellation follows the same shutdown path as a local stop.
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await monitor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static InvalidOperationException AlreadyRunning() => new("当前登记目录已有服务运行，请使用 faber serve status 查看。");

    private static void PreventInheritance(int stream)
    {
        nint handle = GetStdHandle(stream);
        if (handle != 0 && handle != -1 && SetHandleInformation(handle, 1, 0) == 0) throw new IOException();
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int stream);

    [LibraryImport("kernel32.dll")]
    private static partial int SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("libc", EntryPoint = "setsid")]
    private static partial int CreateSession();
}
