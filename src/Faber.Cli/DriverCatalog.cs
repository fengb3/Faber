using System.Text.Json;
using SuperCli;

namespace Faber;

internal sealed record DriverCatalog(IReadOnlySet<string> Keys)
{
    private IReadOnlyCollection<string> Commands { get; init; } = [];

    internal bool ShowRegistrationHelp(string[] route)
    {
        if (route.Length < 2 || !route[0].Equals("printer", StringComparison.OrdinalIgnoreCase)
            || !route[1].Equals("register", StringComparison.OrdinalIgnoreCase))
            return false;

        string prefix = route.Length > 2 && !route[2].StartsWith('-') ? $"printer register {route[2]} " : "printer register ";
        if (Commands.Any(name => (name + " ").StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return false;

        const string hint = "未找到对应的登记命令。请用 faber plugin list 查看已安装插件，配置可信源后用 faber plugin search 查找并用 faber plugin install <插件名> 安装驱动。";
        if (route is not [_, _, "--help" or "-h" or "-?"])
            throw new ArgumentException(hint);
        Console.WriteLine(hint);
        return true;
    }

    // SuperCli contract identity consists of the assembly name, public key token and metadata name.
    private const string DriverContract = "Faber.Sdk::Faber.Sdk.IPrinterDriver";

    private const string StorageContract = "Faber.Sdk::Faber.Sdk.IPrinterStorageDriver";
    private const string JobContract = "Faber.Sdk::Faber.Sdk.IPrinterJobDriver";
    private const string JobObjectContract = "Faber.Sdk::Faber.Sdk.IPrinterJobObjectDriver";
    private const string PolicyContract = "Faber.Sdk::Faber.Sdk.IPrinterStatusPolicy";
    private const string ProbeContract = "Faber.Sdk::Faber.Sdk.IPrinterProbeDriver";
    private const string WatchContract = "Faber.Sdk::Faber.Sdk.IPrinterWatchDriver";
    private const string ControlContract = "Faber.Sdk::Faber.Sdk.IPrinterControlDriver";
    private const string CameraContract = "Faber.Sdk::Faber.Sdk.IPrinterCameraDriver";
    private const string CameraStreamContract = "Faber.Sdk::Faber.Sdk.IPrinterCameraStreamDriver";

    internal static string? UserPlugins(string? home, string profile)
    {
        if (home is { Length: > 0 }) return Path.Combine(home, "plugins");
        return Path.IsPathFullyQualified(profile) ? Path.Combine(profile, ".faber", "plugins") : null;
    }

    internal static DriverCatalog Load(CliApplicationBuilder builder, bool managed = false)
    {
        return Index(builder, ManualManifests().Concat(managed ? PluginStore.ActiveManifests() : []));
    }

    internal static string? UserRoot => UserPlugins(Environment.GetEnvironmentVariable("FABER_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify));

    internal static IEnumerable<string> ManualManifests()
    {
        var roots = new[] { Path.Combine(AppContext.BaseDirectory, "plugins"), UserRoot }.OfType<string>();
        return roots.Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateDirectories(root).Prepend(root))
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.supercli.json").Order(StringComparer.Ordinal))
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    internal static DriverCatalog Index(CliApplicationBuilder builder, IEnumerable<string> manifests)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var commands = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in manifests)
        {
            builder.LoadPlugin(path); // Validates the manifest and checks that the library file exists.
            IndexManifest(path, keys, commands);
        }
        return new(keys.Keys.ToHashSet(StringComparer.Ordinal)) { Commands = commands.Keys };
    }

    private static void IndexManifest(string path, Dictionary<string, string> keys, Dictionary<string, string> commands)
    {
        using var file = File.OpenRead(path);
        using var doc = JsonDocument.Parse(file);
        var data = doc.RootElement;
        IndexExports(path, data.GetProperty("exports"), keys);
        foreach (var command in data.GetProperty("commands").EnumerateArray())
        {
            var segments = command.GetProperty("path").EnumerateArray().Select(p => p.GetString()).ToArray();
            if (string.Equals(segments[0], "plugin", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"插件 {path} 使用了保留的 plugin 命令组。");
            string name = string.Join(' ', segments);
            AddUnique(commands, name, path);
        }
    }

    internal static void IndexExports(string path, JsonElement exports, Dictionary<string, string> keys)
    {
        var localDrivers = new HashSet<string>(StringComparer.Ordinal);
        var optional = new HashSet<(string Contract, string Key)>();
        foreach (var export in exports.EnumerateArray())
        {
            var contract = export.GetProperty("contractId").GetString();
            if (contract is not (DriverContract or PolicyContract or ProbeContract or WatchContract or ControlContract or CameraContract or CameraStreamContract
                or StorageContract or JobContract or JobObjectContract)) continue;
            string? key = export.TryGetProperty("key", out var field) ? field.GetString() : null;
            if (key is null || key.Split('/') is not [{ Length: > 0 }, { Length: > 0 }]
                || !string.Equals(key, key.ToLowerInvariant(), StringComparison.Ordinal) || key.Any(char.IsWhiteSpace))
                throw new InvalidOperationException($"插件 {path} 需要小写的 driver/via 驱动标识。");
            if (contract == DriverContract)
            {
                AddUnique(keys, key, path);
                localDrivers.Add(key);
            }
            else if (!optional.Add((contract, key)))
                throw new InvalidOperationException($"插件 {path} 重复声明了 {key} 的可选服务。");
        }

        foreach (var (_, key) in optional)
        {
            if (!localDrivers.Contains(key))
                throw new InvalidOperationException($"插件 {path} 的可选服务必须与驱动 {key} 一同导出。");
        }
    }

    private static void AddUnique(Dictionary<string, string> index, string key, string path)
    {
        if (!index.TryAdd(key, path))
            throw new InvalidOperationException($"插件声明冲突 {key}，来源为 {index[key]} 和 {path}。");
    }
}
