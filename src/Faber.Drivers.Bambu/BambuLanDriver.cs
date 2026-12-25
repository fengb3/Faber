using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

public sealed class BambuLanDriver : IPrinterDriver, IPrinterProbeDriver, IPrinterStatusPolicy
{
    public const string DriverKey = "bambu/lan";
    private readonly ICurrentPrinter current;
    private readonly Func<string, string, string, string[]?, CancellationToken, Task<PrinterObservation>> read;

    public BambuLanDriver(ICurrentPrinter current) : this(current, BambuLanReader.ReadObservationAsync)
    {
    }

    internal BambuLanDriver(ICurrentPrinter current,
        Func<string, string, string, string[]?, CancellationToken, Task<PrinterObservation>> read)
    {
        this.current = current;
        this.read = read;
    }

    public bool RequiresDeviceId => true;
    public int TimeoutSeconds => 19;

    public CredentialInput CredentialInput { get; } = new(
        "FABER_BAMBU_ACCESS_CODE",
        "请输入机身网络设置中显示的 LAN 访问码，按回车确认（输入隐藏）：",
        "LAN 访问码不能为空。",
        "这台打印机尚无可用的访问码。请运行 printer auth set --printerName <别名> 保存，或设置 FABER_BAMBU_ACCESS_CODE。");

    public ConnectionCheck CheckConnection(PrinterConnection connection) => ValidateConnection(connection);

    private static ConnectionCheck ValidateConnection(PrinterConnection connection)
    {
        if (!IsHost(connection.Host))
            return new("--host 需要 IP 地址或 DNS 主机名，请去掉协议、路径及端口。", null);
        if (connection.DeviceId is { } deviceId && (deviceId.Length == 0 || !deviceId.All(char.IsAsciiLetterOrDigit)))
            return new("--device-id 需要打印机序列号，仅接受英文字母和数字。", null);
        return new(null, null);
    }

    public async Task<PrinterProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (host, deviceId, accessCode) = Bind(current, cancellationToken);
            return new(await read(host, deviceId, accessCode, null, cancellationToken), null);
        }
        catch (MqttRequestException ex)
        {
            return new(null, ex.Failure);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            return new(null, ProbeFailure.Transport);
        }
    }

    public Task<PrinterObservation> ReadAsync(PrinterReadRequest request, CancellationToken cancellationToken)
    {
        var (host, deviceId, accessCode) = Bind(current, cancellationToken);
        return read(host, deviceId, accessCode, request.Sections, cancellationToken);
    }

    [SuppressMessage("Usage", "MA0015", Justification = "The invalid connection comes from the registry. The CLI displays the driver validation message verbatim.")]
    internal static (string Host, string DeviceId, string AccessCode) Bind(ICurrentPrinter current, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = current.GetTarget(DriverKey).Connection;
        if (ValidateConnection(connection).Error is { } error)
            throw new ArgumentException(error);
        if (connection.DeviceId is null)
            throw new InvalidOperationException("读取状态需要机身序列号。请使用 printer connection set 并提供 --device-id。");

        string? accessCode = current.ReadCredential(DriverKey);
        if (string.IsNullOrWhiteSpace(accessCode))
            throw new InvalidOperationException("读取拓竹 LAN 状态需要访问码。");

        return (connection.Host, connection.DeviceId, accessCode);
    }

    internal async Task<AmsList> ListAmsAsync(CancellationToken cancellationToken)
    {
        var snapshot = await ReadAsync(new(["feeders"]), cancellationToken);
        var children = snapshot.Relations.Where(r => r.Kind == "contains").ToLookup(r => r.From, r => r.To, StringComparer.Ordinal);
        var entities = snapshot.Entities.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var units = snapshot.Entities.Where(e => e.Components.Any(c => c.Type == FaberComponents.Feeder.Type))
            .Select(e => new AmsUnit(e.Id, children[e.Id].Select(id =>
            {
                var slot = entities[id].Components.Single(c => c.Type == FaberComponents.Slot.Type);
                var data = JsonSerializer.Deserialize(slot.PayloadJson, ComponentJson.Default.FilamentSlot)!;
                return new AmsSlot(id, data.Occupied, data.Material);
            }).ToArray())).ToArray();
        return new(snapshot.Sections.Single(s => s.Section == "feeders").Coverage, units);
    }
    private static bool IsHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 254 || host[0] == '[' || host.Any(char.IsWhiteSpace))
            return false;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork)
                return ip.ToString() == host;

            int zone = host.IndexOf('%');
            return zone < 0 || (zone < host.Length - 1 &&
                host[(zone + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
        }

        string dns = host.EndsWith('.') ? host[..^1] : host;
        return dns.Length <= 253 && !dns.All(c => char.IsAsciiDigit(c) || c == '.') &&
            dns.Split('.').All(label => label.Length is >= 1 and <= 63 &&
                label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}
