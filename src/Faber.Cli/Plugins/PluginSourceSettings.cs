using System.Text.Json;

namespace Faber;

internal sealed record PluginSourceSettings(string Location, string? Sha256)
{
    internal static PluginSourceSettings? Resolve(string? source)
    {
        if (source is not null)
            return new(PluginLocation.Parse(source).Value, null);

        if (Environment.GetEnvironmentVariable("FABER_PLUGIN_SOURCE") is { Length: > 0 } environment)
            return new(PluginLocation.Parse(environment, requireAbsolute: true).Value, null);

        return Read();
    }

    internal static PluginSourceSettings Configure(string? location, string? sha256, bool reset)
    {
        if (reset && (location is not null || sha256 is not null) || location is null && sha256 is not null)
            throw new PluginInstallException("invalid_source", "重置时请单独使用 --reset，固定摘要时请同时提供清单地址。");

        if (reset && ConfigPath is { } path && ExistsWithoutLink(path))
            File.Delete(path);
        return location is not null ? Save(location, sha256) : Resolve(null) ?? new(GitHubReleases.Home, null);
    }

    internal static PluginSourceSettings? Read()
    {
        var path = ConfigPath;
        if (path is null || !ExistsWithoutLink(path))
            return null;

        using var input = File.OpenRead(path);
        if (input.Length > 8192)
            throw InvalidConfig();
        try
        {
            using var data = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var settings = data.RootElement.Deserialize(PluginJson.Default.PluginSourceSettings);
            if (settings is null || (settings.Sha256 is not null && !PluginPaths.IsDigest(settings.Sha256)))
                throw InvalidConfig();
            return settings with { Location = PluginLocation.Parse(settings.Location, requireAbsolute: true).Value };
        }
        catch (JsonException)
        {
            throw InvalidConfig();
        }
    }

    internal static PluginSourceSettings Save(string location, string? sha256)
    {
        if (sha256 is not null && !PluginPaths.IsDigest(sha256))
            throw new PluginInstallException("invalid_source", "清单摘要应为 64 位小写 SHA-256。");

        var source = new PluginSourceSettings(PluginLocation.Parse(location).Value, sha256);
        var path = ConfigPath ?? throw new PluginInstallException("home_required", "请设置 FABER_HOME。");
        var home = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        PluginPaths.RejectLink(home.FullName);
        _ = ExistsWithoutLink(path);
        string temporary = Path.Combine(home.FullName, $".plugin-source-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, source, PluginJson.Default.PluginSourceSettings);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return source;
    }

    private static string? ConfigPath => DriverCatalog.UserRoot is { } root
        ? Path.GetFullPath(Path.Combine(root, "..", "plugin-source.json")) : null;

    private static bool ExistsWithoutLink(string path)
    {
        try
        {
            PluginPaths.RejectLink(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (new FileInfo(path).LinkTarget is not null)
                throw InvalidConfig();
            return false;
        }
        return true;
    }

    private static PluginInstallException InvalidConfig() =>
        new("invalid_source_config", "插件源配置无效，请重新运行 faber plugin source 保存可信清单。");
}
