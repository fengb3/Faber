using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace Faber.Serve;

internal sealed class DashboardAccess
{
    private readonly IPAddress address;
    private readonly IPNetwork? network;

    private DashboardAccess(IPAddress address, IPNetwork? network)
    {
        this.address = address;
        this.network = network;
    }

    internal static DashboardAccess Local { get; } = new(IPAddress.Loopback, null);

    internal static DashboardAccess ForListener(IPAddress address, string? shareLan)
    {
        if (IPAddress.IsLoopback(address)) return Create(address, shareLan, null);
        var prefixes = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.Equals(address))
            .Select(u => u.PrefixLength).ToArray();
        return Create(address, shareLan, prefixes.Length == 1 ? prefixes[0] : null);
    }

    internal static DashboardAccess Create(IPAddress address, string? shareLan, int? interfacePrefix)
    {
        if (IPAddress.IsLoopback(address) && shareLan is null)
            return new(address, null);

        if (address.AddressFamily != AddressFamily.InterNetwork || interfacePrefix is not (> 0 and <= 32)
            || !IPNetwork.TryParse(shareLan, out var scope) || scope.ToString() != shareLan
            || !scope.Contains(address) || scope.PrefixLength < interfacePrefix
            || !IsPrivate(scope))
            throw new ArgumentException("默认仅限回环地址。共享须同时指定 --host 本机私有 IPv4 和 --share-lan 受信 CIDR，网段须包含该地址且不大于所在接口子网。");
        return new(address, scope);
    }

    private static bool IsPrivate(IPNetwork scope) => scope.BaseAddress.GetAddressBytes() switch
    {
        [10, _, _, _] => scope.PrefixLength >= 8,
        [172, >= 16 and <= 31, _, _] => scope.PrefixLength >= 12,
        [192, 168, _, _] => scope.PrefixLength >= 16,
        _ => false
    };

    internal bool Allows(HttpContext context)
    {
        // Only trust Kestrel's socket endpoints. Never take the peer from forwarding headers.
        var connection = context.Connection;
        if (network is not null && IPAddress.Loopback.Equals(connection.LocalIpAddress))
            return Local.Allows(context);
        if (!address.Equals(connection.LocalIpAddress) || connection.RemoteIpAddress is not { } remote
            || !(network?.Contains(remote) ?? IPAddress.IsLoopback(remote))) return false;

        string? host = context.Request.Host.Value;
        string port = connection.LocalPort == 80 ? "" : ":" + connection.LocalPort.ToString(CultureInfo.InvariantCulture);
        string literal = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        return Matches(literal) || (network is null && Matches("localhost"));

        bool Matches(string name) => string.Equals(host, name + port, StringComparison.OrdinalIgnoreCase)
            || (connection.LocalPort == 80 && string.Equals(host, name + ":80", StringComparison.OrdinalIgnoreCase));
    }
}
