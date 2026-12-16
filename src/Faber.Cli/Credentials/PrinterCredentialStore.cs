using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Faber.Credentials;

internal interface IPrinterCredentialStore
{
    string? Read(Guid id);
    void Write(Guid id, string accessCode);
    void Delete(Guid id);
}

internal sealed class PrinterCredentialStore(string directory) : IPrinterCredentialStore
{
    private readonly string filePath = Path.Combine(Path.GetFullPath(directory), "credentials.json");

    public string? Read(Guid id) => Load().GetValueOrDefault(id.ToString("N"));

    // PrinterRegistry holds its writer lock across each read/modify/write and the metadata change.
    public void Write(Guid id, string accessCode)
    {
        if (id == Guid.Empty) throw new ArgumentException("打印机 ID 不能为空。", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(accessCode);
        var codes = Load();
        codes[id.ToString("N")] = accessCode;
        Save(codes);
    }

    public void Delete(Guid id)
    {
        var codes = Load();
        if (codes.Remove(id.ToString("N"))) Save(codes);
    }

    private Dictionary<string, string> Load()
    {
        try
        {
            using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var json = JsonDocument.Parse(file);
            var codes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                var key = property.Name;
                var code = property.Value.GetString();
                if (key.Length != 32 || !Guid.TryParseExact(key, "N", out var id) || id == Guid.Empty ||
                    string.IsNullOrWhiteSpace(code) || !codes.TryAdd(id.ToString("N"), code))
                    throw new JsonException();
            }

            return codes;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Parser diagnostics can contain credential data.
#pragma warning disable MA0054
            throw new InvalidOperationException($"打印机凭据文件格式无效或内容损坏，请检查：{filePath}");
#pragma warning restore MA0054
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"无法读取打印机凭据文件，请检查权限：{filePath}", ex);
        }
    }

    private void Save(Dictionary<string, string> codes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            string temporaryPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            var file = CreatePrivateFile(temporaryPath);
            try
            {
                using (file)
                {
                    JsonSerializer.Serialize(file, codes, Registry.RegistryJson.Default.DictionaryStringString);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, filePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"无法保存打印机凭据文件，请检查目录权限：{filePath}", ex);
        }
    }

    internal static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("无法确定当前 Windows 用户以保护打印机凭据文件。");
            var security = new FileSecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, security);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }
}
