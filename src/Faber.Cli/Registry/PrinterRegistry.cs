using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Credentials;

namespace Faber.Registry;

[SuperCli.Attributes.Output]
internal sealed record RegisteredPrinter(Guid Id, string Name, string Driver, string Via, string Host,
    string? DeviceId, bool HasSavedAccessCode = false)
{
    // Detect a serial that changed away and back while a status command was reading its credential.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal Guid ConnectionRevision { get; init; }
}

internal sealed class PrinterRegistry
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string directory;
    private readonly string filePath;
    private readonly IPrinterCredentialStore credentials;

    public PrinterRegistry() : this(Environment.GetEnvironmentVariable("FABER_HOME") is { Length: > 0 } home
        ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "Faber"))
    {
    }

    public PrinterRegistry(string directory) : this(directory, new PrinterCredentialStore(directory))
    {
    }

    public PrinterRegistry(string directory, IPrinterCredentialStore credentials)
    {
        this.directory = Path.GetFullPath(directory);
        filePath = Path.Combine(this.directory, "printers.json");
        this.credentials = credentials;
    }

    public RegisteredPrinter Add(string name, string driver, string via, string host, string? deviceId, string? accessCode = null)
    {
        ValidateName(name);
        ValidateDriver(driver);
        ValidateConnection(via, host, deviceId);
        if (accessCode is not null) ArgumentException.ThrowIfNullOrWhiteSpace(accessCode);
        return WithLock(printers =>
        {
            EnsureAvailable(printers, name);
            var printer = new RegisteredPrinter(Guid.NewGuid(), name, "bambu", "lan", host, deviceId, accessCode is not null);
            printers.Add(printer);
            Save(printers, accessCode is null ? null : printer.Id, accessCode);
            return printer;
        });
    }

    public IReadOnlyList<RegisteredPrinter> List(string? driver = null) =>
        Load().Where(p => driver is null || Names.Equals(p.Driver, driver)).OrderBy(p => p.Name, Names).ToArray();

    public RegisteredPrinter Get(string name) => Find(Load(), name);

    public string? GetSavedAccessCode(RegisteredPrinter printer)
    {
        var current = FindUnchangedConnection(Load(), printer);
        if (!current.HasSavedAccessCode) return null;

        string? accessCode = credentials.Read(current.Id);
        var confirmed = FindUnchangedConnection(Load(), current);
        if (!confirmed.HasSavedAccessCode)
            throw new InvalidOperationException("已保存的打印机凭据发生变化，请重试。");
        return accessCode;
    }

    public RegisteredPrinter SetAccessCode(string name, string accessCode) => SetAccessCode(Get(name), accessCode);

    public RegisteredPrinter SetAccessCode(RegisteredPrinter printer, string accessCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessCode);
        return WithLock(printers =>
        {
            var current = FindUnchangedConnection(printers, printer);
            if (current.HasSavedAccessCode)
            {
                credentials.Write(current.Id, accessCode);
                return current;
            }

            var updated = current with { HasSavedAccessCode = true };
            printers[printers.IndexOf(current)] = updated;
            Save(printers, updated.Id, accessCode);
            return updated;
        });
    }

    public RegisteredPrinter Rename(string name, string newName)
    {
        ValidateName(newName);
        return WithLock(printers =>
        {
            var current = Find(printers, name);
            EnsureAvailable(printers, newName, current.Id);
            var renamed = current with { Name = newName };
            printers[printers.IndexOf(current)] = renamed;
            Save(printers);
            return renamed;
        });
    }

    public RegisteredPrinter SetConnection(string name, string via, string host, string? deviceId)
    {
        ValidateConnection(via, host, deviceId);
        return WithLock(printers =>
        {
            var current = Find(printers, name);
            bool serialChanged = current.DeviceId is not null && deviceId is not null && current.DeviceId != deviceId;
            var updated = current with
            {
                Via = "lan", Host = host, DeviceId = deviceId ?? current.DeviceId,
                HasSavedAccessCode = current.HasSavedAccessCode && !serialChanged,
                ConnectionRevision = serialChanged ? Guid.NewGuid() : current.ConnectionRevision
            };
            printers[printers.IndexOf(current)] = updated;
            Save(printers, current.HasSavedAccessCode && serialChanged ? current.Id : null);
            return updated;
        });
    }

    public RegisteredPrinter Remove(string name) => WithLock(printers =>
    {
        var current = Find(printers, name);
        printers.Remove(current);
        Save(printers, current.HasSavedAccessCode ? current.Id : null);
        return current;
    });

    private static RegisteredPrinter FindUnchangedConnection(List<RegisteredPrinter> printers, RegisteredPrinter expected)
    {
        var current = printers.Find(p => p.Id == expected.Id);
        if (current is null || current.Host != expected.Host || current.DeviceId != expected.DeviceId ||
            current.ConnectionRevision != expected.ConnectionRevision)
            throw new InvalidOperationException("打印机登记或连接已更改，请确认目标后重试。");
        return current;
    }

    private static RegisteredPrinter Find(List<RegisteredPrinter> printers, string name)
    {
        ValidateName(name);
        return printers.Find(p => Names.Equals(p.Name, name))
            ?? throw new InvalidOperationException($"找不到已登记的打印机“{name}”。");
    }

    private static void EnsureAvailable(List<RegisteredPrinter> printers, string name, Guid? except = null)
    {
        if (printers.Any(p => p.Id != except && Names.Equals(p.Name, name)))
            throw new InvalidOperationException($"打印机别名“{name}”已被使用。");
    }

    private T WithLock<T>(Func<List<RegisteredPrinter>, T> operation)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var writerLock = AcquireWriterLock();
            return operation(Load());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"无法更新打印机登记文件，请检查目录权限或稍后重试：{filePath}", ex);
        }
    }

    // Keep the lock file in place so competing processes always lock the same inode.
    private FileStream AcquireWriterLock()
    {
        var path = Path.Combine(directory, "printers.lock");
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35 && timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(25);
            }
        }
    }

    private List<RegisteredPrinter> Load()
    {
        try
        {
            using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var printers = JsonSerializer.Deserialize<List<RegisteredPrinter>>(file, JsonOptions) ?? throw new JsonException();
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(Names);
            foreach (var printer in printers)
            {
                if (printer is null || printer.Id == Guid.Empty || !ids.Add(printer.Id) || !names.Add(printer.Name))
                    throw new JsonException();

                ValidateName(printer.Name);
                ValidateDriver(printer.Driver);
                ValidateConnection(printer.Via, printer.Host, printer.DeviceId);
            }

            return printers;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidOperationException($"打印机登记文件格式无效或内容损坏，请检查：{filePath}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"无法读取打印机登记文件，请检查权限：{filePath}", ex);
        }
    }

    private void Save(List<RegisteredPrinter> printers, Guid? credentialId = null, string? accessCode = null)
    {
        string temporaryPath = Path.Combine(directory, $"printers.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, printers, JsonOptions);
                file.Flush(flushToDisk: true);
            }

            // Stage the metadata first so only its atomic replacement can fail after a credential change.
            string? previousCode = null;
            if (credentialId is Guid id)
            {
                previousCode = credentials.Read(id);
                UpdateCredential(id, accessCode);
            }
            try
            {
                File.Move(temporaryPath, filePath, overwrite: true);
            }
            catch (Exception ex) when (credentialId is Guid changedId && ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    UpdateCredential(changedId, previousCode);
                }
                catch (Exception undoError) when (undoError is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"登记文件更新失败，也无法还原设备 {credentialId:N} 的访问码。请检查登记目录中的 printers.json 和 credentials.json。",
                        new AggregateException(ex, undoError));
                }
                throw;
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private void UpdateCredential(Guid id, string? accessCode)
    {
        if (accessCode is null) credentials.Delete(id);
        else credentials.Write(id, accessCode);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Any(char.IsControl))
            throw new ArgumentException("请输入打印机别名，去掉首尾空白和控制字符。");
    }

    private static void ValidateDriver(string driver)
    {
        if (!Names.Equals(driver, "bambu"))
            throw new ArgumentException("当前版本的 --driver 仅支持 bambu。");
    }

    private static void ValidateConnection(string via, string host, string? deviceId)
    {
        if (!Names.Equals(via, "lan"))
            throw new ArgumentException("当前版本的 --via 仅支持 lan。");
        if (!IsHost(host))
            throw new ArgumentException("--host 需要 IP 地址或 DNS 主机名，请去掉协议、路径及端口。");
        if (deviceId is not null && (deviceId.Length == 0 || !deviceId.All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("--device-id 需要打印机序列号，仅接受英文字母和数字。");
    }

    private static bool IsHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 254 || host[0] == '[' || host.Any(char.IsWhiteSpace))
            return false;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork)
                return ip.ToString() == host;

            int zone = host.IndexOf('%');
            return zone < 0 || (zone < host.Length - 1 &&
                host[(zone + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
        }

        string dns = host.EndsWith('.') ? host[..^1] : host;
        return dns.Length <= 253 && !dns.All(c => char.IsAsciiDigit(c) || c == '.') &&
            dns.Split('.').All(label => label.Length is >= 1 and <= 63 &&
                label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}
