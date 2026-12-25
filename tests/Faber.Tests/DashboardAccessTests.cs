using System.Net;
using Faber.Serve;
using Microsoft.AspNetCore.Http;

namespace Faber.Tests;

public sealed class DashboardAccessTests
{
    [Theory]
    [InlineData("0.0.0.0", null)]
    [InlineData("::", null)]
    [InlineData("127.0.0.1", "127.0.0.0/8")]
    [InlineData("192.168.8.2", null)]
    [InlineData("192.168.8.2", "0.0.0.0/0")]
    [InlineData("192.168.8.2", "192.168.0.0/16")]
    [InlineData("192.168.8.2", "192.168.9.0/24")]
    [InlineData("192.168.8.2", "192.168.8.1/24")]
    [InlineData("192.168.8.2", "192.168.8.0/24 ")]
    [InlineData("192.168.8.2", "192.168.8.0/33")]
    [InlineData("203.0.113.2", "203.0.113.0/24")]
    [InlineData("::ffff:192.168.8.2", "192.168.8.0/24")]
    public void Rejects_implicit_public_wildcard_or_off_link_sharing(string host, string? share)
    {
        Assert.Throws<ArgumentException>(() => DashboardAccess.Create(IPAddress.Parse(host), share, 24));
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1:8787", true)]
    [InlineData("127.0.0.1", "localhost:8787", true)]
    [InlineData("127.0.0.1", "localhost", false)]
    [InlineData("127.0.0.1", "host.example:8787", false)]
    [InlineData("127.0.0.1", "127.0.0.1:8888", false)]
    [InlineData("192.168.8.2", "localhost:8787", false)]
    [InlineData(null, "127.0.0.1:8787", false)]
    public void Local_only_checks_peer_host_and_port(string? peer, string host, bool expected)
    {
        var context = LocalRequest();
        context.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
        context.Request.Host = new(host);
        Assert.Equal(expected, DashboardAccess.Local.Allows(context));
    }

    [Theory]
    [InlineData("192.168.8.2", true)]
    [InlineData("192.168.8.127", true)]
    [InlineData("192.168.8.128", false)]
    [InlineData("192.168.9.2", false)]
    [InlineData("203.0.113.5", false)]
    [InlineData("127.0.0.1", false)]
    public void Sharing_checks_socket_addresses_even_with_forwarding_headers(string peer, bool expected)
    {
        var ip = IPAddress.Parse("192.168.8.2");
        var access = DashboardAccess.Create(ip, "192.168.8.0/25", 24);
        var context = LocalRequest();
        context.Connection.LocalIpAddress = ip;
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Host = new("192.168.8.2", 8787);
        context.Request.Headers["X-Forwarded-For"] = "192.168.8.7";
        context.Request.Headers["Forwarded"] = "for=192.168.8.7";
        Assert.Equal(expected, access.Allows(context));
        context.Request.Host = new("localhost", 8787);
        Assert.False(access.Allows(context));
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        Assert.Equal(peer == "127.0.0.1", access.Allows(context));
    }

    internal static DefaultHttpContext LocalRequest()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Connection.LocalPort = 8787;
        context.Request.Scheme = "http";
        context.Request.Host = new("127.0.0.1", 8787);
        return context;
    }
}
