using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Credentials;
using Faber.Sdk;

namespace Faber.Registry;

[SuperCli.Attributes.Output]
internal sealed record RegisteredPrinter(Guid Id, string Name, string Driver, string Via, string Host,
    string? DeviceId, bool HasSavedAccessCode = false)
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal JobDefaults? Defaults { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal JobAssociation? Association { get; init; }

    // Detect a serial that changed away and back while a status command was reading its credential.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal Guid ConnectionRevision { get; init; }

    internal bool MatchesObservation(RegisteredPrinter other) =>
        HasSameConnection(other) && HasSavedAccessCode == other.HasSavedAccessCode;

    internal bool HasSameConnection(RegisteredPrinter other) =>
        Id == other.Id && ConnectionRevision == other.ConnectionRevision
        && string.Equals(Driver, other.Driver, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Via, other.Via, StringComparison.OrdinalIgnoreCase)
        && Host == other.Host && DeviceId == other.DeviceId;
}

internal sealed partial class PrinterRegistry
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly RegistryJson Json = new(JsonOptions);
    private readonly string directory;
    private readonly string filePath;
    private readonly IPrinterCredentialStore credentials;
    private readonly PrinterDrivers drivers;

    internal static string Home => Environment.GetEnvironmentVariable("FABER_HOME") is { Length: > 0 } home
        ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "Faber");

    internal string DirectoryPath => directory;

    public PrinterRegistry(PrinterDrivers drivers) : this(Home, null, drivers)
    {
    }

    public PrinterRegistry(string directory, IPrinterCredentialStore? credentials, PrinterDrivers drivers)
    {
        this.directory = Path.GetFullPath(directory);
        filePath = Path.Combine(this.directory, "printers.json");
        this.credentials = credentials ?? new PrinterCredentialStore(this.directory);
        this.drivers = drivers;
    }

    public RegisteredPrinter Add(string name, string driver, string via, string host, string? deviceId, string? accessCode = null)
    {
        ValidateName(name);
        var backend = drivers.Resolve(driver, via);
        backend.Check(new PrinterConnection(host, deviceId));
        if (accessCode is not null) ArgumentException.ThrowIfNullOrWhiteSpace(accessCode);
        return WithLock(printers =>
        {
            EnsureAvailable(printers, name);
            var printer = new RegisteredPrinter(Guid.NewGuid(), name, backend.Id, backend.Via, host, deviceId, accessCode is not null);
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
            // Rotate the generation even when the saved flag stays true. Never persist a hash of the code.
            var updated = current with
            {
                HasSavedAccessCode = true,
                ConnectionRevision = current.HasSavedAccessCode ? Guid.NewGuid() : current.ConnectionRevision
            };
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

    public RegisteredPrinter SetConnection(string name, string via, string host, string? deviceId) =>
        WithLock(printers =>
        {
            var current = Find(printers, name);
            var registration = drivers.Resolve(current.Driver, via);

            var connection = new PrinterConnection(host, deviceId ?? current.DeviceId);
            var validated = registration.Check(connection);
            bool identityChanged = !Names.Equals(current.Via, registration.Via)
                || (current.DeviceId is not null && current.DeviceId != connection.DeviceId);
            if (!identityChanged)
            {
                var previous = registration.InspectConnection(new PrinterConnection(current.Host, current.DeviceId));
                identityChanged = previous.Error is not null || previous.CredentialEndpoint != validated.CredentialEndpoint;
            }
            var updated = current with
            {
                Via = registration.Via, Host = connection.Host, DeviceId = connection.DeviceId,
                HasSavedAccessCode = current.HasSavedAccessCode && !identityChanged,
                Association = identityChanged ? null : current.Association,
                Defaults = identityChanged ? null : current.Defaults,
                ConnectionRevision = Guid.NewGuid()
            };
            printers[printers.IndexOf(current)] = updated;
            Save(printers, current.HasSavedAccessCode && identityChanged ? current.Id : null);
            return updated;
        });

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
        if (current is null || !current.HasSameConnection(expected))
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

    private T WithLock<T>(Func<List<RegisteredPrinter>, T> operation, CancellationToken token = default)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var writerLock = AcquireWriterLock(token);
            token.ThrowIfCancellationRequested();
            return operation(Load());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"无法更新打印机登记文件，请检查目录权限或稍后重试：{filePath}", ex);
        }
    }

    // Keep the lock file in place so competing processes always lock the same inode.
    private FileStream AcquireWriterLock(CancellationToken token)
    {
        var path = Path.Combine(directory, "printers.lock");
        var timer = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35 && timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (token.CanBeCanceled) token.WaitHandle.WaitOne(25);
                else Thread.Sleep(25);
            }
        }
    }

    private List<RegisteredPrinter> Load()
    {
        try
        {
            using var file = OpenRegistry();
            if (file is null)
                return [];

            var printers = JsonSerializer.Deserialize(file, Json.ListRegisteredPrinter) ?? throw new JsonException();
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(Names);
            foreach (var printer in printers)
            {
                if (printer is null || printer.Id == Guid.Empty || !ids.Add(printer.Id) || !names.Add(printer.Name))
                    throw new JsonException();

                ValidateName(printer.Name);
                if (string.IsNullOrWhiteSpace(printer.Driver) || string.IsNullOrWhiteSpace(printer.Via) ||
                    printer.Driver.Contains('/') || printer.Via.Contains('/') || string.IsNullOrWhiteSpace(printer.Host))
                    throw new JsonException();
            }

            return printers;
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

    private FileStream? OpenRegistry()
    {
        try
        {
            return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private void Save(List<RegisteredPrinter> printers, Guid? credentialId = null, string? accessCode = null,
        CancellationToken token = default)
    {
        string temporaryPath = Path.Combine(directory, $"printers.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, printers, Json.ListRegisteredPrinter);
                file.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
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
            throw new ArgumentException("请用 --printerName 指定非空打印机别名，去掉首尾空白和控制字符。");
    }
}

[JsonSerializable(typeof(List<RegisteredPrinter>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class RegistryJson : JsonSerializerContext;
