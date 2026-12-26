using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SuperCli;

namespace Faber;

internal static class PluginStore
{
    private const long MaxBytes = PluginTransfer.MaxPackageBytes;
    private const string DirectoryName = ".faber-managed-v1";

    private static string? Root => DriverCatalog.UserRoot is { } user ? Path.Combine(user, DirectoryName) : null;

    internal static FileStream? OpenReadLease()
    {
        var root = Root;
        return Directory.Exists(root) ? OpenLease(root, exclusive: false) : null;
    }

    internal static IEnumerable<string> ActiveManifests() =>
        Root is { } root ? ReadReceipts(root).Select(receipt => Manifest(root, receipt)) : [];

    internal static PluginItem[] List()
    {
        using var lease = OpenReadLease();
        var managed = lease is null ? [] : ReadReceipts(Root!).Select(r => Item(r, "installed"));
        return DriverCatalog.ManualManifests().Select(path =>
        {
            using var file = File.OpenRead(path);
            using var manifest = JsonDocument.Parse(file);
            var data = manifest.RootElement;
            return new PluginItem(data.GetProperty("id").GetString()!, null, data.GetProperty("rid").GetString()!,
                "unmanaged", "installed", DriverKeys(path, data));
        }).Concat(managed).OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    internal static async Task<PluginItem[]> InstallAsync(string id, string? source, string? version, bool update,
        CancellationToken cancellationToken, HttpClient? client = null, bool preview = false, bool offline = false)
    {
        CheckId(id);
        var catalog = await PluginSource.OpenAsync(source, cancellationToken, client, preview, offline);
        var release = catalog.Select(id, version);
        var root = Root ?? throw new PluginInstallException("home_required", "请设置 FABER_HOME。");
        Prepare(root);
        using var lease = OpenLease(root, exclusive: true);
        var current = ReadReceipts(root);
        var previous = current.SingleOrDefault(receipt => receipt.Id == id);
        if (update && previous is null)
            throw new PluginInstallException("not_installed", $"插件 {id} 未由 Faber 安装。使用 faber plugin install {id}。");

        if (previous is not null)
        {
            var comparison = PluginPaths.VersionKey(release.Version).CompareTo(PluginPaths.VersionKey(previous.Version));
            if (comparison == 0 && release.Sha256 != previous.Sha256)
                throw new PluginInstallException("version_conflict", "同版本的包校验值已变化，请使用新的插件版本。");
            if (comparison == 0 || (comparison < 0 && version is null))
            {
                _ = Manifest(root, previous);
                return [Item(previous, "unchanged")];
            }
        }

        await StageAndActivateAsync(root, catalog, release, current, previous, cancellationToken);
        return [new(id, release.Version, release.Rid, "managed", previous is null ? "installed" : "updated", release.Drivers)];
    }

    private static async Task StageAndActivateAsync(string root, PluginSource catalog, PluginRelease release,
        PluginReceipt[] current, PluginReceipt? previous, CancellationToken cancellationToken)
    {
        string generation = Guid.NewGuid().ToString("N");
        string payload = Path.Combine(root, "packages", generation);
        string snapshot = Path.Combine(root, generation + ".zip");
        bool committed = false;
        try
        {
            await CopyVerifiedAsync(catalog, release, snapshot, cancellationToken);
            Directory.CreateDirectory(payload);
            Extract(snapshot, payload, cancellationToken);
            var receipt = ReadPackage(payload, generation, release);
            var manifest = Manifest(root, receipt);
            if (previous is not null && previous.PluginId != receipt.PluginId)
                throw new PluginInstallException("identity_conflict", "更新包的原生插件 ID 与已安装版本不同。");

            var builder = CliApplication.CreateBuilder();
            _ = DriverCatalog.Index(builder, DriverCatalog.ManualManifests()
                .Concat(current.Where(r => r.Id != release.Id).Select(r => Manifest(root, r))).Append(manifest));
            // SuperCli builds the combined command and service catalogs without opening native connections.
            var application = PrinterApplication.Build(builder);
            await application.DisposeAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var temporaryReceipt = Path.Combine(root, generation + ".json");
            await File.WriteAllTextAsync(temporaryReceipt, JsonSerializer.Serialize(receipt, PluginJson.Default.PluginReceipt),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryReceipt, ReceiptPath(root, release.Id), overwrite: true);
            committed = true;
        }
        finally
        {
            TryDeleteFile(snapshot);
            TryDeleteFile(Path.Combine(root, generation + ".json"));
            // An interrupted installation can leave an inactive generation. Discovery only reads receipts.
            if (!committed)
                TryDeletePayload(payload);
        }

        if (previous is not null)
            TryDeletePayload(Path.Combine(root, "packages", previous.Generation));

    }

    internal static PluginItem[] Uninstall(string id)
    {
        CheckId(id);
        if (Root is not { } root || !Directory.Exists(root))
            return [new(id, null, PluginSource.Rid, "managed", "absent", [])];

        using var lease = OpenLease(root, exclusive: true);
        var receipt = ReadReceipts(root).SingleOrDefault(r => r.Id == id);
        if (receipt is null)
            return [new(id, null, PluginSource.Rid, "managed", "absent", [])];

        File.Delete(ReceiptPath(root, id));
        TryDeletePayload(Path.Combine(root, "packages", receipt.Generation));
        return [Item(receipt, "uninstalled")];
    }

    private static void Prepare(string root)
    {
        var user = Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        PluginPaths.RejectLink(user.FullName);
        Directory.CreateDirectory(root);
        PluginPaths.RejectLink(root);
        foreach (var name in new[] { "active", "packages" })
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            PluginPaths.RejectLink(path);
        }
    }

    private static FileStream OpenLease(string root, bool exclusive)
    {
        PluginPaths.RejectLink(Path.GetDirectoryName(root)!);
        PluginPaths.RejectLink(root);
        string path = Path.Combine(root, "lease");
        if (File.Exists(path) || new FileInfo(path).LinkTarget is not null)
            PluginPaths.RejectLink(path);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                exclusive ? FileShare.None : FileShare.ReadWrite);
        }
        catch (IOException ex) when (!OperatingSystem.IsWindows() || (ex.HResult & 0xffff) is 32 or 33)
        {
            throw new PluginInstallException("plugin_busy", "插件正在使用或管理中。结束相关 Faber 命令或用 faber serve stop 停止服务后重试。");
        }
    }

    private static PluginReceipt[] ReadReceipts(string root)
    {
        string active = Path.Combine(root, "active");
        if (!Directory.Exists(active))
            return [];

        PluginPaths.RejectLink(active);
        return Directory.EnumerateFiles(active, "*.json").Order(StringComparer.Ordinal).Select(path =>
        {
            PluginPaths.RejectLink(path);
            using var file = File.OpenRead(path);
            var receipt = JsonSerializer.Deserialize(file, PluginJson.Default.PluginReceipt);
            if (receipt is null || !PluginPaths.IsId(receipt.Id) || !PluginPaths.IsVersion(receipt.Version)
                || !PluginPaths.IsDigest(receipt.Sha256) || !Guid.TryParseExact(receipt.Generation, "N", out _)
                || !PluginPaths.IsComponent(receipt.Manifest) || !IsManifest(receipt.Manifest)
                || string.IsNullOrWhiteSpace(receipt.PluginId) || receipt.Drivers is null
                || receipt.Files is not { Length: > 0 and <= 256 }
                || Path.GetFileName(path) != receipt.Id + ".json")
                throw new PluginInstallException("invalid_receipt", "插件安装记录损坏。");
            return receipt;
        }).ToArray();
    }

    private static string Manifest(string root, PluginReceipt receipt)
    {
        string packages = Path.Combine(root, "packages");
        string directory = Path.Combine(packages, receipt.Generation);
        PluginPaths.RejectLink(packages);
        PluginPaths.RejectLink(directory);
        if (!Inventory(directory).SequenceEqual(receipt.Files))
            throw new PluginInstallException("installed_integrity", "已安装插件的文件与安装记录不符。请卸载后从可信清单重新安装。");
        string manifest = Path.Combine(directory, receipt.Manifest);
        PluginPaths.RejectLink(manifest);
        using var file = File.OpenRead(manifest);
        using var data = JsonDocument.Parse(file);
        string? library = data.RootElement.GetProperty("library").GetString();
        if (!PluginPaths.IsComponent(library))
            throw new PluginInstallException("unsafe_path", "插件原生库必须是清单同目录下的文件。");
        PluginPaths.RejectLink(Path.Combine(directory, library));
        return manifest;
    }

    private static PluginFile[] Inventory(string directory)
    {
        long remaining = MaxBytes;
        var files = new List<PluginFile>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((directory, 0));
        int entries = 0;
        while (pending.TryDequeue(out var item))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(item.Path))
            {
                PluginPaths.RejectLink(path);
                if (++entries > 256 * 8 || item.Depth >= 8)
                    throw new PluginInstallException("installed_integrity", "已安装插件的目录超出限制。");
                if (Directory.Exists(path))
                {
                    pending.Enqueue((path, item.Depth + 1));
                    continue;
                }

                using var file = File.OpenRead(path);
                remaining -= file.Length;
                if (remaining < 0 || files.Count >= 256)
                    throw new PluginInstallException("installed_integrity", "已安装插件的文件超出限制。");
                files.Add(new(Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/'),
                    Convert.ToHexStringLower(SHA256.HashData(file))));
            }
        }

        return files.OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();
    }

    private static async Task CopyVerifiedAsync(PluginSource catalog, PluginRelease release, string snapshot, CancellationToken token)
    {
        await using var copy = new FileStream(snapshot, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await catalog.CopyPackageAsync(release, copy, token);
        copy.Position = 0;
        string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(copy, token));
        if (!string.Equals(actual, release.Sha256, StringComparison.Ordinal))
            throw new PluginInstallException("checksum_mismatch", "插件包 SHA-256 与可信清单不符。");
    }

    private static void Extract(string snapshot, string destination, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(snapshot);
        if (archive.Entries.Count is 0 or > 256)
            throw new PluginInstallException("invalid_package", "插件 ZIP 必须包含 1 至 256 个条目。");

        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            bool directory = entry.FullName.EndsWith('/');
            string name = directory ? entry.FullName[..^1] : entry.FullName;
            if (!entries.Add(name))
                throw new PluginInstallException("unsafe_package", "插件 ZIP 含无效路径、链接或重复条目。");

            string path = EntryPath(entry, destination, name, directory, spelling);
            if (directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }

            if (entry.Length > MaxBytes - total)
                throw new PluginInstallException("package_too_large", "插件解压后超过 256 MiB。");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            total += ExtractFile(input, output, entry.Length, token);
        }
    }

    private static string EntryPath(ZipArchiveEntry entry, string destination, string name, bool directory,
        Dictionary<string, string> spelling)
    {
        string[] parts = name.Split('/');
        int kind = (entry.ExternalAttributes >> 16) & 0xf000;
        if (parts.Length > 8 || parts.Any(part => !PluginPaths.IsComponent(part))
            || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
            || (kind != 0 && kind != (directory ? 0x4000 : 0x8000))
            || (parts.Length > 1 && IsManifest(parts[^1])))
            throw new PluginInstallException("unsafe_package", "插件 ZIP 含无效路径或链接。");

        for (int index = 0; index < parts.Length; index++)
        {
            string prefix = string.Join('/', parts, 0, index + 1);
            if (!spelling.TryAdd(prefix, prefix) && spelling[prefix] != prefix)
                throw new PluginInstallException("unsafe_package", "插件 ZIP 含大小写冲突。");
        }

        return Path.Combine(destination, Path.Combine(parts));
    }

    private static long ExtractFile(Stream input, Stream output, long expected, CancellationToken token)
    {
        Span<byte> buffer = stackalloc byte[8192];
        long written = 0;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            written += count;
            if (written > expected)
                break;
            output.Write(buffer[..count]);
        }

        return written == expected ? written : throw new PluginInstallException("invalid_package", "插件 ZIP 文件长度不符。");
    }

    private static PluginReceipt ReadPackage(string payload, string generation, PluginRelease release)
    {
        var manifests = Directory.EnumerateFiles(payload).Where(IsManifest).ToArray();
        if (manifests.Length != 1)
            throw new PluginInstallException("invalid_package", "插件 ZIP 根目录必须含一份 SuperCli 清单。");

        var path = manifests[0];
        using var file = File.OpenRead(path);
        using var document = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var data = document.RootElement;
        if (data.GetProperty("rid").GetString() != PluginSource.Rid)
            throw new PluginInstallException("incompatible_platform", "原生插件清单与当前平台不匹配。");
        if (!data.GetProperty("schemaVersion").TryGetInt32(out int schema) || schema != 2
            || !data.GetProperty("abiVersion").TryGetInt32(out int abi) || abi != 2)
            throw new PluginInstallException("incompatible_abi", "原生插件需要 SuperCli 清单及 ABI 版本 2。");

        var library = data.GetProperty("library").GetString();
        if (!PluginPaths.IsComponent(library) || !File.Exists(Path.Combine(payload, library)))
            throw new PluginInstallException("invalid_package", "插件 ZIP 中缺少清单指定的原生库。");
        if (!MatchesPlatform(Path.Combine(payload, library)))
            throw new PluginInstallException("incompatible_platform", "插件原生库格式或处理器架构与当前平台不匹配。");
        var keys = DriverKeys(path, data);
        if (!keys.SequenceEqual(release.Drivers.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new PluginInstallException("invalid_package", "插件驱动标识与可信清单不符。");
        return new(release.Id, release.Version, release.Rid, release.Sha256, generation, Path.GetFileName(path),
            data.GetProperty("id").GetString()!, keys, Inventory(payload));
    }

    // Reject obvious mismatches without running any library initializers during installation.
    private static bool MatchesPlatform(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[64];
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length)
            return false;

        if (OperatingSystem.IsWindows())
        {
            if (!header.StartsWith("MZ"u8)) return false;
            file.Position = BinaryPrimitives.ReadUInt32LittleEndian(header[60..]);
            return file.ReadAtLeast(header, 24, throwOnEndOfStream: false) >= 24
                && header.StartsWith("PE\0\0"u8) && BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) == 0x8664
                && (BinaryPrimitives.ReadUInt16LittleEndian(header[22..]) & 0x2000) != 0;
        }
        if (OperatingSystem.IsLinux())
            return header.StartsWith("\u007fELF"u8) && header[4] == 2 && header[5] == 1
                && BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) == 3
                && BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == 62;
        return OperatingSystem.IsMacOS() && BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xfeedfacf
            && BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == 0x0100000c
            && BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) == 6;
    }

    private static string[] DriverKeys(string path, JsonElement data)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        DriverCatalog.IndexExports(path, data.GetProperty("exports"), keys);
        return keys.Keys.Order(StringComparer.Ordinal).ToArray();
    }

    private static bool IsManifest(string path) => path.EndsWith(".supercli.json", StringComparison.OrdinalIgnoreCase);

    private static PluginItem Item(PluginReceipt receipt, string state) =>
        new(receipt.Id, receipt.Version, receipt.Rid, "managed", state, receipt.Drivers);

    private static string ReceiptPath(string root, string id) => Path.Combine(root, "active", id + ".json");

    private static void CheckId(string id)
    {
        if (!PluginPaths.IsId(id))
            throw new PluginInstallException("invalid_id", "插件短名须以小写字母开头，只能包含小写字母、数字和连字符。");
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unused staging file cannot participate in discovery.
        }
    }

    private static void TryDeletePayload(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                PluginPaths.RejectLink(Path.GetDirectoryName(path)!);
                PluginPaths.RejectLink(path);
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PluginInstallException)
        {
            // Discovery ignores retired payloads even if the OS still holds a file open.
        }
    }
}
