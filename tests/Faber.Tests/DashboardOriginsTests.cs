using Faber.Serve;
using Microsoft.AspNetCore.Http;

namespace Faber.Tests;

public sealed class DashboardOriginsTests
{
    [Theory]
    [InlineData("*")]
    [InlineData("null")]
    [InlineData("https://*.example.test")]
    [InlineData("https://example.test/")]
    [InlineData("https://example.test/path")]
    [InlineData("https://user@example.test")]
    [InlineData("https://example.test; img-src *")]
    [InlineData("http://::1:9000")]
    [InlineData("http://[fe80::1%25loopback]:9000")]
    [InlineData("http://[::1]:080")]
    [InlineData("http://[::ffff:127.0.0.1]:9000")]
    public void Rejects_origins_that_are_not_safe_to_insert_into_csp(string configured)
    {
        Assert.Throws<InvalidOperationException>(() => new DashboardOrigins(configured));
    }

    [Theory]
    [InlineData("/", "frame-ancestors 'none'")]
    [InlineData("/embed", "frame-ancestors http://127.0.0.1:9000 https://example.test")]
    public async Task Only_embed_allows_the_configured_ancestors(string path, string directive)
    {
        var context = Request("HEAD", null);
        context.Request.Path = path;
        var route = Dashboard.Find(context.Request);
        Assert.NotNull(route);
        await route.WriteAsync(context, new("http://127.0.0.1:9000, https://example.test"));
        Assert.EndsWith(directive, context.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("http://127.0.0.1:8787", true, false)]
    [InlineData("http://127.0.0.1:9000", true, true)]
    [InlineData("http://127.0.0.1:9001", false, false)]
    [InlineData("https://127.0.0.1:9000", false, false)]
    [InlineData("null", false, false)]
    public void Origin_is_checked_even_when_the_request_includes_authorization(string? origin, bool allowed, bool cors)
    {
        var context = Request("GET", origin);
        context.Request.Headers.Authorization = "Bearer fixture";
        Assert.Equal(allowed, new DashboardOrigins("http://127.0.0.1:9000").AllowApi(context));
        Assert.Equal(cors ? origin : "", context.Response.Headers.AccessControlAllowOrigin.ToString());
    }

    [Fact]
    public void Cross_origin_access_defaults_to_closed_and_preflight_does_not_grant_credentials()
    {
        const string origin = "http://127.0.0.1:9000";
        Assert.False(new DashboardOrigins(null).AllowApi(Request("GET", origin)));
        Assert.Equal("'none'", new DashboardOrigins(null).Ancestors);
        var preflight = Request("OPTIONS", origin);
        preflight.Request.Headers.AccessControlRequestMethod = "GET";
        Assert.True(new DashboardOrigins(origin).AllowApi(preflight));
        Assert.Equal(204, preflight.Response.StatusCode);
        Assert.Equal(origin, preflight.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal("GET", preflight.Response.Headers.AccessControlAllowMethods.ToString());
        Assert.Equal(0, preflight.Response.Headers.AccessControlAllowHeaders.Count);
        var post = Request("OPTIONS", origin);
        post.Request.Headers.AccessControlRequestMethod = "POST";
        Assert.False(new DashboardOrigins(origin).AllowApi(post));
        Assert.Equal(0, preflight.Response.Headers.AccessControlAllowCredentials.Count);
    }

    [Theory]
    [InlineData("[::1]:8787", "http://[::1]:8787", true, false)]
    [InlineData("[::1]:8787", "http://[::1]:9000", true, true)]
    [InlineData("[::1]:8787", "http://[::1]:9001", false, false)]
    [InlineData("[::1]:8787", "https://[::1]:9000", false, false)]
    [InlineData("[::1]:8787", "http://::1:9000", false, false)]
    [InlineData("[::ffff:127.0.0.1]:8787", "http://[::ffff:7f00:1]:8787", true, false)]
    [InlineData("[::192.0.2.1]:8787", "http://[::c000:201]:8787", true, false)]
    [InlineData("127.0.0.1:8787", "http://127.0.0.1:8787", true, false)]
    [InlineData("localhost:8787", "http://localhost:8787", true, false)]
    [InlineData("localhost:8787", "http://localhost:9000", true, true)]
    [InlineData("localhost:8787", "http://localhost:9001", false, false)]
    public void Checks_literal_and_named_hosts_and_their_ports(string host, string origin, bool allowed, bool cors)
    {
        var context = Request("GET", origin);
        context.Request.Host = new(host);
        var configuration = new DashboardOrigins("http://[::1]:9000,http://localhost:9000");
        Assert.Equal(allowed, configuration.AllowApi(context));
        Assert.Equal(cors ? origin : "", context.Response.Headers.AccessControlAllowOrigin.ToString());
    }

    private static DefaultHttpContext Request(string method, string? origin)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Host = new("127.0.0.1", 8787);
        if (origin is not null) context.Request.Headers.Origin = origin;
        return context;
    }
}
