using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Faber.Serve;

internal sealed class DashboardOrigins
{
    private readonly HashSet<string> origins = new(StringComparer.Ordinal);

    internal DashboardOrigins(string? configured)
    {
        foreach (string entry in (configured ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry != Canonical(entry))
                throw new InvalidOperationException("FABER_DASHBOARD_TRUSTED_ORIGINS 必须填写规范的 HTTP(S) 来源，不含路径或通配符。");
            origins.Add(entry);
        }
    }

    internal string Ancestors => origins.Count == 0 ? "'none'" : string.Join(' ', origins);

    internal bool AllowApi(HttpContext context)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.Vary = "Origin";
        if (!request.Headers.TryGetValue("Origin", out var values))
            return !HttpMethods.IsOptions(request.Method)
                && request.Headers["Sec-Fetch-Site"].ToString() is "" or "none" or "same-origin";
        if (values.Count != 1 || values[0] is not string origin || origin != Canonical(origin)) return false;
        if (origin == Canonical(request.Scheme + "://" + request.Host)) return !HttpMethods.IsOptions(request.Method);
        if (!origins.Contains(origin)) return false;

        headers.AccessControlAllowOrigin = origin;
        if (!HttpMethods.IsOptions(request.Method))
        {
            headers.AccessControlExposeHeaders = "X-Observed-At";
            return true;
        }

        if (request.Headers.AccessControlRequestMethod != "GET") return false;
        headers.AccessControlAllowMethods = "GET";
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return true;
    }

    private static string? Canonical(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        string host = uri.HostNameType == UriHostNameType.IPv6 ? BrowserIpv6Host(uri) : uri.IdnHost;
        return uri.Scheme + "://" + host.ToLowerInvariant()
            + (uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture));
    }

    private static string BrowserIpv6Host(Uri uri)
    {
        // Uri.Host keeps IPv6 brackets. Browsers also serialize a dotted IPv4 tail as hex.
        string host = uri.Host;
        if (!host.Contains('.', StringComparison.Ordinal)) return host;
        int tail = host.LastIndexOf(':') + 1;
        var address = IPAddress.Parse(host.AsSpan(tail, host.Length - tail - 1)).GetAddressBytes().AsSpan();
        return string.Create(CultureInfo.InvariantCulture,
            $"{host.AsSpan(0, tail)}{BinaryPrimitives.ReadUInt16BigEndian(address):x}:{BinaryPrimitives.ReadUInt16BigEndian(address[2..]):x}]");
    }
}
