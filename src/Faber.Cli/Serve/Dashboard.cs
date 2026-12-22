using Microsoft.AspNetCore.Http;

namespace Faber.Serve;

internal sealed record Dashboard(string Name, string ContentType)
{
    internal static Dashboard? Find(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return null;
        return request.Path.Value switch
        {
            "/" => new("index.html", "text/html"),
            "/embed" => new("index.html", "text/html"),
            "/dashboard.js" => new("dashboard.js", "text/javascript"),
            "/dashboard.css" => new("dashboard.css", "text/css"),
            "/integration.js" => new("integration.js", "text/javascript"),
            "/sdk.js" => new("sdk.js", "text/javascript"),
            "/SOURCE.md" => new("SOURCE.md", "text/plain"),
            _ => null
        };
    }

    internal async Task WriteAsync(HttpContext context, DashboardOrigins origins)
    {
        using var file = typeof(Dashboard).Assembly.GetManifestResourceStream("Dashboard." + Name)
            ?? throw new InvalidOperationException();
        var response = context.Response;
        response.ContentType = ContentType + "; charset=utf-8";
        response.ContentLength = file.Length;
        response.Headers.XContentTypeOptions = "nosniff";
        string themeAssets = DashboardThemes.AssetSource(context.Request);
        response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; "
            + $"connect-src 'self'; img-src data:{themeAssets}; font-src{(themeAssets.Length == 0 ? " 'none'" : themeAssets)}; "
            + "media-src blob:; base-uri 'none'; form-action 'none'; frame-ancestors "
            + (context.Request.Path == "/embed" ? origins.Ancestors : "'none'");
        if (Name is "integration.js" or "sdk.js") response.Headers.AccessControlAllowOrigin = "*";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (HttpMethods.IsGet(context.Request.Method))
            await file.CopyToAsync(response.Body, context.RequestAborted);
    }
}
