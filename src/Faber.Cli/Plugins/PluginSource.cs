using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Faber;

internal sealed record PluginSource(PluginLocation? Location, PluginRelease[] Packages, HttpClient? Client)
{
    internal static string Rid => RuntimeInformation.RuntimeIdentifier;

    internal static async Task<PluginSource> OpenAsync(string? source, CancellationToken token, HttpClient? client = null,
        bool preview = false, bool offline = false)
    {
        var settings = PluginSourceSettings.Resolve(source);
        var location = settings is null ? null : PluginLocation.Parse(settings.Location);
        if (offline && location is not { Address: null })
            throw new PluginInstallException("offline", "离线时请用 --source 指定本机 catalog.json。");

        var packages = location is null
            ? await GitHubReleases.DiscoverAsync(preview, client, token)
            : await FetchAsync(location, settings?.Sha256, client, token);
        return new(location, preview ? packages : packages.Where(p => !p.Version.Contains('-')).ToArray(), client);
    }

    internal static async Task<PluginRelease[]> FetchAsync(PluginLocation location, string? digest, HttpClient? client,
        CancellationToken token)
    {
        using var stream = new MemoryStream();
        await PluginTransfer.CopyAsync(location, stream, catalog: true, token, client);
        stream.Position = 0;
        if (digest is { } expected)
        {
            string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new PluginInstallException("catalog_checksum_mismatch", "插件清单 SHA-256 与配置值不符。");
            stream.Position = 0;
        }

        return ReadCatalog(stream);
    }

    private static PluginRelease[] ReadCatalog(Stream stream)
    {
        PluginSourceCatalog? catalog;
        try
        {
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
            catalog = json.RootElement.Deserialize(PluginJson.Default.PluginSourceCatalog);
        }
        catch (JsonException)
        {
            throw new PluginInstallException("invalid_source", "插件清单 JSON 无效。");
        }

        if (catalog is not { SchemaVersion: 1, Packages: not null })
            throw new PluginInstallException("invalid_source", "需要 schemaVersion 为 1 的插件清单。");

        if (!catalog.Packages.All(IsValid) || catalog.Packages.DistinctBy(p => (p.Id, p.Version, p.Rid)).Count() != catalog.Packages.Length)
            throw new PluginInstallException("invalid_source", "插件清单条目不完整、无效或重复。");

        return catalog.Packages;
    }

    internal Task CopyPackageAsync(PluginRelease release, Stream destination, CancellationToken token) =>
        PluginTransfer.CopyAsync((release.Origin ?? Location!).Sibling(release.File), destination, catalog: false, token, Client);

    private static bool IsValid(PluginRelease? package) =>
        package is not null && PluginPaths.IsId(package.Id) && PluginPaths.IsVersion(package.Version)
        && (package.SdkVersion is null || PluginPaths.IsVersion(package.SdkVersion))
        && package.AbiVersion is null or > 0 && !string.IsNullOrWhiteSpace(package.Rid) && PluginPaths.IsDigest(package.Sha256)
        && PluginPaths.IsComponent(package.File) && package.File.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        && package.Drivers is not null && !package.Drivers.Any(string.IsNullOrWhiteSpace);

    internal static string SdkVersion { get; } = typeof(Sdk.IPrinterDriver).Assembly.GetName().Version!.ToString(3);

    private static bool MatchesSdk(PluginRelease package) => package.SdkVersion is null || package.SdkVersion == SdkVersion;

    internal PluginItem[] Search(string? driver, string? id = null) => Packages
        .Where(p => p.Rid == Rid && p.AbiVersion is null or 2 && MatchesSdk(p) && (id is null || p.Id == id)
            && (driver is null || p.Drivers.Contains(driver, StringComparer.Ordinal)))
        .OrderBy(p => p.Id, StringComparer.Ordinal).ThenByDescending(p => PluginPaths.VersionKey(p.Version))
        .Select(p => new PluginItem(p.Id, p.Version, p.Rid, "catalog", "available", p.Drivers)).ToArray();

    internal PluginRelease Select(string id, string? version)
    {
        if (version is not null && !PluginPaths.IsVersion(version))
            throw new PluginInstallException("invalid_version", "请指定三段数字版本，例如 1.0.0，预览版可带 -rc.1 后缀。");

        var versions = Packages.Where(p => p.Id == id && (version is null || p.Version == version)).ToArray();
        if (versions.Length == 0)
            throw new PluginInstallException("not_found", $"清单中没有匹配的插件 {id}。");

        var platform = versions.Where(p => p.Rid == Rid).ToArray();
        if (platform.Length == 0)
            throw new PluginInstallException("incompatible_platform", $"插件 {id} 没有适用于 {Rid} 的包。");
        var compatible = platform.Where(p => p.AbiVersion is null or 2).ToArray();
        if (compatible.Length == 0)
            throw new PluginInstallException("incompatible_abi", $"插件 {id} 没有适用于 SuperCli ABI 2 的包。");
        return compatible.Where(MatchesSdk).MaxBy(p => PluginPaths.VersionKey(p.Version))
            ?? throw new PluginInstallException("incompatible_sdk", $"插件 {id} 没有适用于 Faber.Sdk {SdkVersion} 的包。");
    }
}

internal static class PluginPaths
{
    internal static bool IsId(string? name) => IsComponent(name) && name.Length <= 64
        && char.IsAsciiLetterLower(name[0]) && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    internal static bool IsVersion(string? text)
    {
        if (text is null)
            return false;
        var parts = text.Split("-rc.", 2, StringSplitOptions.None);
        return Version.TryParse(parts[0], out var version) && version.Build >= 0 && version.Revision == -1
            && version.ToString() == parts[0] && (parts.Length == 1 || int.TryParse(parts[1],
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int rc)
                && rc > 0 && parts[1].All(char.IsAsciiDigit) && parts[1][0] != '0');
    }

    internal static (Version Version, bool Stable, int Candidate) VersionKey(string text)
    {
        var parts = text.Split("-rc.", 2, StringSplitOptions.None);
        return (Version.Parse(parts[0]), parts.Length == 1,
            parts.Length == 1 ? 0 : int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static bool IsDigest(string? text) =>
        text is { Length: 64 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    internal static bool IsComponent([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? name)
    {
        if (name is not { Length: > 0 and <= 128 } || name[0] == '.' || name[^1] == '.'
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            return false;

        var stem = name.Split('.', 2)[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    internal static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new PluginInstallException("unsafe_path", "插件路径不能使用符号链接或目录联接。");
    }
}

public sealed class PluginInstallException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

internal sealed record PluginSourceCatalog(int SchemaVersion, PluginRelease[] Packages);
internal sealed record PluginRelease(string Id, string Version, string Rid, string File, string Sha256, string[] Drivers,
    string? SdkVersion = null, int? AbiVersion = null)
{
    [JsonIgnore]
    internal PluginLocation? Origin { get; init; }
}
internal sealed record PluginError(string Code, string Message);
internal sealed record PluginItem(string Id, string? Version, string Rid, string Source, string State, string[] Drivers);
internal sealed record PluginResult(string Action, PluginItem[] Plugins, PluginError? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PluginSourceSettings? Source = null);
internal sealed record PluginReceipt(string Id, string Version, string Rid, string Sha256, string Generation, string Manifest,
    string PluginId, string[] Drivers, PluginFile[] Files);
internal sealed record PluginFile(string Name, string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PluginSourceCatalog))]
[JsonSerializable(typeof(PluginResult))]
[JsonSerializable(typeof(PluginReceipt))]
[JsonSerializable(typeof(PluginSourceSettings))]
internal sealed partial class PluginJson : JsonSerializerContext;
