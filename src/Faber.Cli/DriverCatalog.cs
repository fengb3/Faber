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

    // Use SuperCli's generated catalog so the host and installer agree after SDK changes.
    private static readonly Dictionary<string, string> HostImports = GeneratedServiceCatalog.Create().Imports
        .ToDictionary(i => i.Metadata.ContractId, i => i.Metadata.Fingerprint, StringComparer.Ordinal);
    private static readonly Dictionary<string, string> HostExports = GeneratedServiceCatalog.Create().Exports
        .ToDictionary(e => e.Metadata.ContractId, e => e.Metadata.Fingerprint, StringComparer.Ordinal);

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
        using var doc = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var data = doc.RootElement;
        CheckContracts(data.GetProperty("imports"), HostExports, required: true);
        CheckContracts(data.GetProperty("exports"), HostImports, required: false);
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

    private static void CheckContracts(JsonElement services, Dictionary<string, string> host, bool required)
    {
        foreach (var service in services.EnumerateArray())
        {
            string contract = service.GetProperty("contractId").GetString()
                ?? throw new InvalidOperationException("插件服务缺少契约标识。");
            if (!contract.StartsWith("Faber.Sdk::", StringComparison.Ordinal))
                continue;
            if (!host.TryGetValue(contract, out string? expected) && !required)
                continue; // A newer plugin can offer optional services this host does not consume.
            if (expected is null || service.GetProperty("fingerprint").GetString() != expected)
                throw new PluginInstallException("incompatible_sdk", $"插件的 SDK 服务契约与当前宿主不兼容：{contract}。");
        }
    }

    internal static void IndexExports(string path, JsonElement exports, Dictionary<string, string> keys)
    {
        var localDrivers = new HashSet<string>(StringComparer.Ordinal);
        var optional = new HashSet<(string Contract, string Key)>();
        foreach (var export in exports.EnumerateArray())
        {
            var contract = export.GetProperty("contractId").GetString();
            if (contract is null || !HostImports.ContainsKey(contract)) continue;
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
