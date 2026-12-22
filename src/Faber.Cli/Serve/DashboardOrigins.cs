using System.Globalization;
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
                throw new InvalidOperationException("FABER_DASHBOARD_ORIGINS 必须填写规范的 HTTP(S) 来源，不含路径或通配符。");
            origins.Add(entry);
        }
    }

    internal string Ancestors => origins.Count == 0 ? "'none'" : string.Join(' ', origins);

    internal bool AllowApi(HttpContext context)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.Vary = "Origin";
        if (!request.Headers.TryGetValue("Origin", out var values)) return !HttpMethods.IsOptions(request.Method);
        if (values.Count != 1 || values[0] is not string origin || origin != Canonical(origin)) return false;
        if (origin == Canonical(request.Scheme + "://" + request.Host)) return !HttpMethods.IsOptions(request.Method);
        if (!origins.Contains(origin)) return false;

        headers.AccessControlAllowOrigin = origin;
        if (!HttpMethods.IsOptions(request.Method))
        {
            headers.AccessControlExposeHeaders = "X-Observed-At";
            return true;
        }

        headers.AccessControlAllowMethods = "GET, POST";
        headers.AccessControlAllowHeaders = "Authorization, Content-Type";
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return true;
    }

    private static string? Canonical(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return uri.Scheme + "://" + uri.IdnHost.ToLowerInvariant()
            + (uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture));
    }
}
