using System.Net;
using System.Net.Sockets;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

public sealed class BambuLanDriver : IPrinterDriver
{
    private readonly Func<string, string, string, CancellationToken, Task<PrinterSnapshot>> read;

    public BambuLanDriver() : this(BambuLanReader.ReadAsync)
    {
    }

    internal BambuLanDriver(Func<string, string, string, CancellationToken, Task<PrinterSnapshot>> read)
    {
        this.read = read;
    }

    public string Id => "bambu";
    public string Via => "lan";

    public void ValidateConnection(PrinterConnection connection)
    {
        if (!IsHost(connection.Host))
            throw new ArgumentException("--host 需要 IP 地址或 DNS 主机名，请去掉协议、路径及端口。");
        if (connection.DeviceId is { } deviceId && (deviceId.Length == 0 || !deviceId.All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("--device-id 需要打印机序列号，仅接受英文字母和数字。");
    }

    public Task<PrinterSnapshot> ReadStatusAsync(PrinterConnection connection, Func<string?> readCredential,
        CancellationToken cancellationToken = default)
    {
        ValidateConnection(connection);
        if (connection.DeviceId is null)
            throw new InvalidOperationException("读取状态需要机身序列号。请使用 printer connection set 并提供 --device-id。");

        string? accessCode = readCredential();
        if (string.IsNullOrWhiteSpace(accessCode))
            throw new InvalidOperationException("读取拓竹 LAN 状态需要访问码。");

        return read(connection.Host, connection.DeviceId, accessCode, cancellationToken);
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
