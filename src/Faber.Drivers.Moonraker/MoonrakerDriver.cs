using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Moonraker;

public sealed class MoonrakerDriver : IPrinterDriver
{
    private const string StatusQuery = "printer/objects/query?print_stats=state,filename,info&display_status=progress"
        + "&virtual_sdcard=progress&extruder=temperature&heater_bed=temperature&webhooks=state";

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public string Id => "moonraker";
    public string Via => "lan";

    public void ValidateConnection(PrinterConnection connection) => _ = GetBaseAddress(connection.Host);

    public static bool HasSameEndpoint(string firstHost, string secondHost)
    {
        var first = GetBaseAddress(firstHost);
        var second = GetBaseAddress(secondHost);
        return first.Scheme == second.Scheme && first.Port == second.Port && first.DnsSafeHost == second.DnsSafeHost;
    }

    public async Task<PrinterSnapshot> ReadStatusAsync(PrinterConnection connection, Func<string?> readCredential,
        CancellationToken cancellationToken = default)
    {
        var endpoint = GetBaseAddress(connection.Host);
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, StatusQuery));
        if (readCredential()?.Trim() is { Length: > 0 } apiKey)
        {
            if (apiKey.Any(character => character is < '!' or > '~'))
                throw new ArgumentException("Moonraker API Key 格式无效。");

            request.Headers.Add("X-Api-Key", apiKey);
        }

        try
        {
            using var response = await Client.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new IOException("Moonraker 拒绝授权。请检查 API Key 或受信任客户端设置。");
            if (!response.IsSuccessStatusCode)
                throw new IOException($"Moonraker 状态查询返回 HTTP {(int)response.StatusCode}。");

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
            return MoonrakerStatus.Parse(document.RootElement, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("等待 Moonraker 状态超时。请检查服务地址和网络连接。");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException("无法通过 HTTP 连接 Moonraker。请检查服务地址和网络连接。", ex);
        }
        catch (JsonException ex)
        {
            throw new IOException("Moonraker 返回的状态 JSON 无效。", ex);
        }
    }

    private static Uri GetBaseAddress(string host)
    {
        const string error = "--host 需要 Moonraker 的 IP、主机名或 HTTP(S) 根地址，可指定端口。";
        if (string.IsNullOrWhiteSpace(host) || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || host.IndexOfAny(['@', '?', '#', '\\']) >= 0)
            throw new ArgumentException(error);

        string address = host;
        if (!address.Contains("://", StringComparison.Ordinal))
        {
            address = address.TrimEnd('/');
            if (!address.StartsWith('[') && IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                address = $"[{address}]";
            if (!address.Contains(':') || address.EndsWith(']'))
                address += ":7125";
            address = $"http://{address}";
        }

        if (address.TrimEnd('/').EndsWith(':') || !Uri.TryCreate(address, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https") || endpoint.Host.Length == 0 || endpoint.Port == 0
            || endpoint.AbsolutePath != "/")
            throw new ArgumentException(error);

        return endpoint;
    }
}
