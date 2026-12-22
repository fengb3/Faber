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
            "/dashboard.js" => new("dashboard.js", "text/javascript"),
            "/dashboard.css" => new("dashboard.css", "text/css"),
            "/SOURCE.md" => new("SOURCE.md", "text/plain"),
            _ => null
        };
    }

    internal async Task WriteAsync(HttpContext context)
    {
        using var file = typeof(Dashboard).Assembly.GetManifestResourceStream("Dashboard." + Name)
            ?? throw new InvalidOperationException();
        var response = context.Response;
        response.ContentType = ContentType + "; charset=utf-8";
        response.ContentLength = file.Length;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; "
            + "connect-src 'self'; img-src data:; media-src blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (HttpMethods.IsGet(context.Request.Method))
            await file.CopyToAsync(response.Body, context.RequestAborted);
    }
}
