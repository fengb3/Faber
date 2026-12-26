using System.Text.Json;

namespace Faber;

internal static class GitHubReleases
{
    internal const string Home = "https://github.com/fengb3/Faber/releases";
    private const string Api = "https://api.github.com/repos/fengb3/Faber/releases";
    private const string AssetPrefix = "/github-production-release-asset/1475297083/";
    private const int PageSize = 10;

    internal static bool IsAssetRedirect(Uri target) =>
        target.Scheme == Uri.UriSchemeHttps && target.IsDefaultPort && target.UserInfo.Length == 0
        && target.Host == "release-assets.githubusercontent.com" && target.Fragment.Length == 0
        && target.IsWellFormedOriginalString() && target.AbsolutePath.StartsWith(AssetPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(target.AbsolutePath.AsSpan(AssetPrefix.Length), "D", out _);

    internal static PluginLocation Asset(string tag, string name)
    {
        if (!PluginPaths.IsComponent(tag) || !PluginPaths.IsComponent(name))
            throw InvalidRelease();
        return PluginLocation.Parse($"{Home}/download/{tag}/{name}") with { ReleaseAsset = true };
    }

    internal static async Task<PluginRelease[]> DiscoverAsync(bool preview, HttpClient? client, CancellationToken token)
    {
        var packages = new Dictionary<(string Id, string Version, string Rid), PluginRelease>();
        try
        {
            // Bound discovery even if the API repeats a page. Never follow a Link or URL from JSON.
            for (int page = 1; page <= 2; page++)
            {
                var url = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Api}?per_page={PageSize}&page={page}");
                using var stream = new MemoryStream();
                await PluginTransfer.CopyAsync(new(url, new Uri(url)), stream, catalog: true, token, client);
                stream.Position = 0;
                using var releases = await JsonDocument.ParseAsync(stream,
                    new JsonDocumentOptions { AllowDuplicateProperties = false }, token);
                foreach (var release in releases.RootElement.EnumerateArray())
                {
                    if (release.GetProperty("draft").GetBoolean() || (!preview && release.GetProperty("prerelease").GetBoolean()))
                        continue;
                    await AddCatalogAsync(release, packages, client, token);
                }
                if (releases.RootElement.GetArrayLength() < PageSize)
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or JsonException or ArgumentException)
        {
            throw InvalidRelease();
        }

        if (packages.Count == 0)
        {
            string channel = preview ? "含预览版" : "稳定版";
            throw new PluginInstallException("catalog_unavailable",
                $"fengb3/Faber 最近 20 个 GitHub Releases（{channel}）中没有可用的 catalog.json。请等待发布或用 --source 指定可信本机清单。");
        }

        return [.. packages.Values];
    }

    private static async Task AddCatalogAsync(JsonElement release,
        Dictionary<(string Id, string Version, string Rid), PluginRelease> packages, HttpClient? client, CancellationToken token)
    {
        var assets = release.GetProperty("assets").EnumerateArray().ToDictionary(
            item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        if (!assets.TryGetValue("catalog.json", out var catalog))
            return;
        var location = Asset(release.GetProperty("tag_name").GetString()!, "catalog.json");
        var entries = await PluginSource.FetchAsync(location, Digest(catalog), client, token);
        foreach (var entry in entries)
        {
            if (entry.SdkVersion is null || entry.AbiVersion is null
                || !assets.TryGetValue(entry.File, out var asset) || entry.Sha256 != Digest(asset))
                throw InvalidRelease();

            var key = (entry.Id, entry.Version, entry.Rid);
            if (packages.TryGetValue(key, out var previous) && previous.Sha256 != entry.Sha256)
                throw new PluginInstallException("version_conflict", $"GitHub 上插件 {entry.Id} 的同版本摘要不一致。");
            packages.TryAdd(key, entry with { Origin = location });
        }
    }

    private static string Digest(JsonElement asset)
    {
        string? digest = asset.GetProperty("digest").GetString();
        if (asset.GetProperty("state").GetString() != "uploaded" || digest is null
            || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !PluginPaths.IsDigest(digest[7..]))
            throw InvalidRelease();
        return digest[7..];
    }

    private static PluginInstallException InvalidRelease() =>
        new("invalid_source", "GitHub Release 数据无效，请核对标签、清单、插件附件及 SHA-256。");
}
