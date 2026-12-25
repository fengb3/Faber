using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Moonraker;

public sealed class MoonrakerDriver(ICurrentPrinter current) : IPrinterDriver, IPrinterProbeDriver, IPrinterStatusPolicy
{
    public const string DriverKey = "moonraker/lan";
    private const string Query = "printer/objects/query?";
    private const string StatusFields = "print_stats=state,filename,info&display_status=progress"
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

    public bool RequiresDeviceId => false;
    public int TimeoutSeconds => 9;

    public CredentialInput CredentialInput { get; } = new("FABER_MOONRAKER_API_KEY",
        "请输入 Moonraker API Key，按回车确认（输入隐藏）：", "Moonraker API Key 不能为空。", null);

    public ConnectionCheck CheckConnection(PrinterConnection connection)
    {
        try
        {
            var endpoint = GetBaseAddress(connection.Host);
            var host = endpoint.DnsSafeHost;
            if (host.Contains(':'))
                host = $"[{host}]";
            return new(null, $"{endpoint.Scheme}://{host}:{endpoint.Port}");
        }
        catch (ArgumentException ex)
        {
            return new(ex.Message, null);
        }
    }

    public async Task<PrinterProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return new(await ReadAsync(new(["status"]), cancellationToken), null);
        }
        catch (ArgumentException)
        {
            return new(null, ProbeFailure.Configuration);
        }
        catch (TimeoutException)
        {
            return new(null, ProbeFailure.Transport);
        }
        catch (IOException ex)
        {
            return new(null, ex.InnerException switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => ProbeFailure.Authentication,
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => ProbeFailure.Permission,
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => ProbeFailure.Certificate,
                HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError } => ProbeFailure.Transport,
                _ => ProbeFailure.Protocol
            });
        }
    }

    public async Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = GetBaseAddress(current.GetTarget(DriverKey).Connection.Host);
        bool discovery = request.Sections.Length == 0;
        bool status = request.Sections.Contains("status", StringComparer.Ordinal);
        bool toolheads = request.Sections.Contains("toolheads", StringComparer.Ordinal);
        MoonrakerToolheads? inventory = null;
        if (discovery || toolheads)
        {
            using var response = await GetAsync(endpoint, "printer/objects/list", cancellationToken);
            inventory = MoonrakerToolheads.Parse(response.RootElement);
        }

        var fields = new List<string>();
        if (status)
            fields.Add(StatusFields);
        if (toolheads)
            inventory!.AddQueryFields(fields, status);
        using var reading = fields.Count == 0 ? null
            : await GetAsync(endpoint, Query + string.Join('&', fields), cancellationToken);
        var snapshot = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        if (discovery)
            snapshot.SetAvailableSections(["status", "toolheads"], "complete");

        foreach (string section in request.Sections.Distinct(StringComparer.Ordinal))
        {
            switch (section)
            {
                case "status":
                    snapshot.Root.Add(FaberComponents.PrintStatus, MoonrakerStatus.Parse(reading!.RootElement));
                    snapshot.SetCoverage(section, "complete");
                    break;
                case "toolheads":
                    snapshot.SetCoverage(section, inventory!.AddTo(snapshot, reading?.RootElement ?? default));
                    break;
                default:
                    snapshot.SetCoverage(section, "unsupported");
                    break;
            }
        }
        return snapshot.Build();
    }

    public async Task<MoonrakerServerInfo> ReadServerInfoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = GetBaseAddress(current.GetTarget(DriverKey).Connection.Host);
        using var doc = await GetAsync(endpoint, "server/info", cancellationToken);
        var result = MoonrakerStatus.Property(doc.RootElement, "result");
        if (result.ValueKind != JsonValueKind.Object)
            throw new IOException("Moonraker 返回的响应缺少服务信息。");
        var connected = MoonrakerStatus.Property(result, "klippy_connected");
        return new(connected.ValueKind is JsonValueKind.True or JsonValueKind.False ? connected.GetBoolean() : null,
            MoonrakerStatus.Text(result, "klippy_state"), MoonrakerStatus.Text(result, "moonraker_version"),
            MoonrakerStatus.Text(result, "api_version_string"));
    }

    [SuppressMessage("Usage", "MA0015", Justification = "The invalid credential comes from the host. The CLI displays the driver validation message verbatim.")]
    private async Task<JsonDocument> GetAsync(Uri endpoint, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, path));
        if (current.ReadCredential(DriverKey)?.Trim() is { Length: > 0 } apiKey)
        {
            if (apiKey.Any(character => character is < '!' or > '~'))
                throw new ArgumentException("Moonraker API Key 格式无效。");

            request.Headers.Add("X-Api-Key", apiKey);
        }

        try
        {
            using var response = await Client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string message = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "Moonraker 拒绝授权。请检查 API Key 或受信任客户端设置。"
                    : $"Moonraker 状态查询返回 HTTP {(int)response.StatusCode}。";
                throw new IOException(message, new HttpRequestException(message, null, response.StatusCode));
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("等待 Moonraker 状态超时。请检查服务地址和网络连接。", ex);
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

    [SuppressMessage("Usage", "MA0015", Justification = "CheckConnection returns the exception message verbatim as the Chinese CLI validation error.")]
    [SuppressMessage("Security", "S5332", Justification = "Moonraker serves HTTP on LAN port 7125 by default. Explicit HTTPS endpoints retain their scheme.")]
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
