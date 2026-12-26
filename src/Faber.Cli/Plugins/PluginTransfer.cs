using System.Net;

namespace Faber;

internal sealed record PluginLocation(string Value, Uri? Address, bool ReleaseAsset = false)
{
    internal static PluginLocation Parse(string? value, bool requireAbsolute = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096)
            throw InvalidLocation();

        if (value.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || !address.IsWellFormedOriginalString()
                || address.Scheme != Uri.UriSchemeHttps || address.Host.Length == 0
                || value.AsSpan().IndexOfAny("\\%?#@") >= 0
                || !address.AbsolutePath[1..].Split('/').All(PluginPaths.IsComponent))
                throw InvalidLocation();
            return new(address.AbsoluteUri, address);
        }

        if (requireAbsolute && !Path.IsPathFullyQualified(value))
            throw InvalidLocation();
        var path = Path.GetFullPath(value);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw InvalidLocation();
        return new(path, null);
    }

    internal PluginLocation Sibling(string name)
    {
        // A ZIP basename is also safe as a relative URI segment.
        if (!PluginPaths.IsComponent(name))
            throw InvalidLocation();
        if (Address is null)
            return new(Path.Combine(Path.GetDirectoryName(Value)!, name), null);
        var sibling = new Uri(Address, name);
        return new(sibling.AbsoluteUri, sibling, ReleaseAsset);
    }

    private static PluginInstallException InvalidLocation() =>
        new("invalid_source", "请指定本机清单文件或可信 HTTPS 静态清单。环境变量中的本机路径必须为绝对路径。");
}

internal static class PluginTransfer
{
    internal const long MaxPackageBytes = 256L * 1024 * 1024;
    private static readonly HttpClient Network = CreateClient(useProxy: true);
    private static readonly HttpClient Loopback = CreateClient(useProxy: false);

    private static HttpClient CreateClient(bool useProxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = useProxy,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
    });

    internal static async Task CopyAsync(PluginLocation location, Stream output, bool catalog, CancellationToken token,
        HttpClient? client = null)
    {
        long max = catalog ? 1024L * 1024 : MaxPackageBytes;
        if (location.Address is null)
        {
            PluginPaths.RejectLink(location.Value);
            await using var input = File.OpenRead(location.Value);
            CheckSize(input.Length, max, catalog);
            await CopyBoundedAsync(input, output, max, catalog, token);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(catalog ? 15 : 60));
        try
        {
            client ??= location.Address.IsLoopback ? Loopback : Network;
            using var response = await DownloadAsync(client, location.Address, location.ReleaseAsset, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new PluginInstallException("source_http", $"插件源返回 HTTP {(int)response.StatusCode}。");
            CheckSize(response.Content.Headers.ContentLength, max, catalog);
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            await CopyBoundedAsync(input, output, max, catalog, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new PluginInstallException("source_timeout", "插件源请求超时。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new PluginInstallException("source_unavailable", "无法从可信 HTTPS 插件源读取文件。请检查网络和证书。");
        }
    }

    private static async Task<HttpResponseMessage> DownloadAsync(HttpClient client, Uri address, bool releaseAsset,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.UserAgent.ParseAdd("Faber-Plugin-Manager/1");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is < 300 or >= 400)
            return response;

        using (response)
        {
            if (releaseAsset && response.StatusCode == HttpStatusCode.Found
                && response.Headers.Location is { IsAbsoluteUri: true } target && GitHubReleases.IsAssetRedirect(target))
            {
                // A fresh anonymous GET, with no further redirects, shares the original request deadline.
                return await DownloadAsync(client, target, releaseAsset: false, token);
            }
        }

        throw new PluginInstallException("source_redirect", "已拒绝插件源重定向。自定义源请使用可信清单的最终地址。");
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, long max, bool catalog, CancellationToken token)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            total += count;
            CheckSize(total, max, catalog);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    private static void CheckSize(long? size, long max, bool catalog)
    {
        if (size > max)
            throw catalog ? new PluginInstallException("invalid_source", "插件清单超过 1 MiB。")
                : new PluginInstallException("package_too_large", "插件 ZIP 超过 256 MiB。");
    }
}
