using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Faber.Serve;

internal sealed record ThemeManifest(string? Id, string? Name, string? Version, int InterfaceVersion, string[]? Assets);
internal sealed record ThemeOption(string Id, string Name, string? Version, string[] Assets);
internal sealed record ThemeCatalog(ThemeOption[] Themes, string[] Unavailable, string Custom);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ThemeManifest))]
[JsonSerializable(typeof(ThemeCatalog))]
internal sealed partial class ThemeJson : JsonSerializerContext;

internal sealed partial class DashboardThemes(string home)
{
    internal const string Route = "/dashboard-themes";
    private const int MaxCss = 256 * 1024;
    private const int MaxAsset = 4 * 1024 * 1024;
    private const string CssType = "text/css; charset=utf-8";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string directory = Path.Combine(home, "themes");
    private readonly string custom = Path.Combine(home, "custom.css");

    private sealed record Theme(ThemeOption Option, byte[] Css);

    internal static string AssetSource(HttpRequest request)
    {
        // Build the CSP host source from a parsed authority, never raw header text.
        if (request.Scheme is not ("http" or "https")
            || !Uri.TryCreate(request.Scheme + "://" + request.Host, UriKind.Absolute, out var origin)
            || origin.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || origin.UserInfo.Length > 0 || origin.PathAndQuery != "/" || origin.Fragment.Length > 0)
            return "";
        return " " + origin.Scheme + "://" + origin.GetComponents(UriComponents.HostAndPort, UriFormat.UriEscaped) + Route + "/";
    }

    internal async Task WriteAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        bool get = HttpMethods.IsGet(request.Method);
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox; frame-ancestors 'none'";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (!get && !HttpMethods.IsHead(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "GET, HEAD";
            return;
        }

        string path = request.Path.Value![Route.Length..];
        string? contentType = CssType;
        byte[]? bytes;
        if (path == "/catalog")
        {
            var entries = ReadCatalog();
            string personal = Exists(custom) ? "unavailable" : "absent";
            if (ReadCss(custom) is not null) personal = "available";
            var catalog = new ThemeCatalog(entries.Values.OfType<Theme>().Select(item => item.Option).ToArray(),
                entries.Where(item => item.Value is null).Select(item => item.Key).ToArray(), personal);
            bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, ThemeJson.Default.ThemeCatalog);
            contentType = "application/json; charset=utf-8";
        }
        else if (path == "/custom.css")
        {
            bytes = ReadCss(custom);
        }
        else
        {
            (bytes, contentType) = ReadResource(path);
        }

        if (bytes is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        response.ContentType = contentType;
        response.ContentLength = bytes.Length;
        if (get) await response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    private static bool IsSafe(string path, bool folder)
    {
        var attributes = File.GetAttributes(path);
        return !attributes.HasFlag(FileAttributes.ReparsePoint) && !attributes.HasFlag(FileAttributes.Device)
            && attributes.HasFlag(FileAttributes.Directory) == folder;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;

    private static byte[]? ReadFile(string path, int size)
    {
        try
        {
            if (!IsSafe(path, false)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 || file.Length > size) return null;
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            return file.ReadByte() == -1 ? data : null;
        }
        catch (Exception error) when (IsFileError(error))
        {
            return null;
        }
    }

    private static byte[]? ReadCss(string path, string[]? assets = null)
    {
        var bytes = ReadFile(path, MaxCss);
        if (bytes is null) return null;
        try
        {
            string css = StrictUtf8.GetString(bytes);
            // Use literal identifiers and resource paths so the import rule cannot be obfuscated with CSS escapes.
            if (css.Contains('\\') || css.Contains('\0') || css.Contains("@import", StringComparison.OrdinalIgnoreCase))
                return null;
            return ValidCss(css, assets ?? []) ? bytes : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool ValidCss(string css, string[] assets)
    {
        var closing = new Stack<char>();
        bool hasRule = false;
        int position = 0;
        while (position < css.Length)
        {
            int start = position;
            char character = css[position++];
            switch (character)
            {
                case '/' when position < css.Length && css[position] == '*':
                    position = CommentEnd(css, position + 1);
                    break;
                case '"' or '\'':
                    position = css.IndexOf(character, position) + 1;
                    break;
                case 'u' or 'U' when css.AsSpan(start).StartsWith("url(", StringComparison.OrdinalIgnoreCase):
                    position = ResourceEnd(css, start + 4, assets);
                    break;
                case '{':
                    hasRule = true;
                    closing.Push('}');
                    break;
                case '[':
                    closing.Push(']');
                    break;
                case '(':
                    closing.Push(')');
                    break;
                case '}' or ']' or ')':
                    if (!closing.TryPop(out char expected) || expected != character) return false;
                    break;
            }

            if (position <= start) return false;
        }

        return hasRule && closing.Count == 0;
    }

    private static int CommentEnd(string css, int start)
    {
        int end = css.IndexOf("*/", start, StringComparison.Ordinal);
        return end < 0 ? -1 : end + 2;
    }

    private static int ResourceEnd(string css, int start, string[] assets)
    {
        int end = css.IndexOf(')', start);
        if (end < 0) return -1;
        string url = css[start..end].Trim();
        if (url.Length >= 2 && (url[0] is '"' or '\'') && url[^1] == url[0])
            url = url[1..^1];
        return assets.Contains(url, StringComparer.Ordinal) ? end + 1 : -1;
    }

    private static bool IsId(string value) => value is not ("default" or "custom" or "catalog")
        && FileSegment().IsMatch(value) && !value.Contains('.');

    private static string? AssetType(string name) => Path.GetExtension(name) switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".avif" => "image/avif",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        _ => null,
    };

    private static bool IsAsset(string path) => path.StartsWith("assets/", StringComparison.Ordinal)
        && path.Length <= 180 && path.Split('/').All(segment => FileSegment().IsMatch(segment)) && AssetType(path) is not null;

    private static string? AssetPath(string package, string asset)
    {
        string[] segments = asset.Split('/');
        foreach (string segment in segments[..^1])
        {
            package = Path.Combine(package, segment);
            if (!IsSafe(package, true)) return null;
        }

        string path = Path.Combine(package, segments[^1]);
        return IsSafe(path, false) && new FileInfo(path).Length is > 0 and <= MaxAsset ? path : null;
    }

    private SortedDictionary<string, Theme?> ReadCatalog(string? only = null)
    {
        var entries = new SortedDictionary<string, Theme?>(StringComparer.Ordinal);
        try
        {
            if (!IsSafe(directory, true)) return entries;
            foreach (var group in Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName)
                .OfType<string>().GroupBy(name => name.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
                    ? name[..^4].ToLowerInvariant() : name.ToLowerInvariant(), StringComparer.Ordinal))
            {
                if (!IsId(group.Key) || (only is not null && group.Key != only)) continue;
                // Recognize names even when their case or kind is wrong so collisions fail consistently across OSes.
                entries.Add(group.Key, group.Count() == 1 ? ReadTheme(group.Key, group.First()) : null);
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            entries.Clear();
        }

        return entries;
    }

    private Theme? ReadTheme(string id, string name)
    {
        string path = Path.Combine(directory, name);
        try
        {
            if (name == id + ".css" && ReadCss(path) is { } single)
                return new(new(id, id, null, []), single);
            if (name != id || !IsSafe(path, true) || ReadFile(Path.Combine(path, "theme.json"), 16 * 1024) is not { } manifest)
                return null;
            var info = JsonSerializer.Deserialize(manifest, ThemeJson.Default.ThemeManifest);
            if (info is not { Name.Length: > 0 and <= 64, Version.Length: > 0 and <= 32, InterfaceVersion: 1 }
                || info.Id != id || string.IsNullOrWhiteSpace(info.Name) || string.IsNullOrWhiteSpace(info.Version)
                || info.Name.Any(char.IsControl) || info.Version.Any(char.IsControl))
                return null;
            string[] assets = info.Assets ?? [];
            if (assets.Length > 32 || assets.Distinct(StringComparer.Ordinal).Count() != assets.Length
                || assets.Any(asset => asset is null || !IsAsset(asset) || AssetPath(path, asset) is null)
                || ReadCss(Path.Combine(path, "theme.css"), assets) is not { } css)
                return null;
            return new(new(id, info.Name, info.Version, assets), css);
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            return null;
        }
    }

    private (byte[]?, string?) ReadResource(string path)
    {
        int separator = path.Length > 1 ? path.IndexOf('/', 1) : -1;
        if (separator < 0) return (null, null);
        string id = path[1..separator];
        if (!IsId(id) || !ReadCatalog(id).TryGetValue(id, out var theme) || theme is null) return (null, null);
        string resource = path[(separator + 1)..];
        // A fresh base URL also changes relative CSS resource URLs in the browser cache.
        if (resource.StartsWith("rev-", StringComparison.Ordinal))
        {
            int versionEnd = resource.IndexOf('/');
            if (versionEnd < 0 || !IsId(resource[..versionEnd])) return (null, null);
            resource = resource[(versionEnd + 1)..];
        }

        if (resource == "theme.css") return (theme.Css, CssType);
        if (!theme.Option.Assets.Contains(resource, StringComparer.Ordinal)) return (null, null);
        try
        {
            string? asset = AssetPath(Path.Combine(directory, id), resource);
            return (asset is null ? null : ReadFile(asset, MaxAsset), AssetType(resource));
        }
        catch (Exception error) when (IsFileError(error))
        {
            return (null, null);
        }
    }

    // A portable lowercase path. Reject DOS device names even when they carry an extension.
    [GeneratedRegex(@"\A(?!(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z))[a-z0-9][a-z0-9_-]{0,47}(?:\.[a-z0-9_-]{1,16})?\z",
        RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex FileSegment();
}
