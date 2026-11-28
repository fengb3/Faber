using System.Diagnostics;
using System.Text.Json;

namespace Faber.Tests;

public sealed class CliTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-cli-");

    [Fact]
    public async Task VersionMatchesTheBuiltCli()
    {
        var result = await RunRoot("--version");
        Assert.Equal(0, result.Code);
        var version = typeof(Registry.PrinterRegistry).Assembly.GetName().Version!;
        Assert.Equal(version.ToString(3), result.Output.Trim());
    }

    [Fact]
    public async Task RegistryCommandsWorkAcrossSeparateInvocations()
    {
        var added = await Success("add", "--printerName", "bench", "--driver", "bambu", "--via", "lan", "--host", "desk.local");
        string id = added.GetProperty("id").GetString()!;
        var set = await Success("connection", "set", "--printerName", "bench", "--via", "lan", "--host", "192.0.2.10", "--device-id", "TEST123");
        Assert.Equal("TEST123", set.GetProperty("deviceId").GetString());
        await Success("rename", "--printerName", "bench", "--new-name", "工作台");
        var info = await Success("info", "--printerName", "工作台");
        Assert.Equal(id, info.GetProperty("id").GetString());
        Assert.Equal("192.0.2.10", info.GetProperty("host").GetString());
        var list = await Success("list", "--driver", "bambu", "--output", "json");
        Assert.Equal("工作台", Assert.Single(list.EnumerateArray()).GetProperty("name").GetString());
        await Success("remove", "--printerName", "工作台");
        Assert.Empty((await Success("list")).EnumerateArray());
    }

    [Fact]
    public async Task StatusExplainsHowToSupplyMissingConnectionDetails()
    {
        await Success("add", "--printerName", "bench", "--driver", "bambu", "--via", "lan", "--host", "desk.local");
        var missingSerial = await Run("status", "--printerName", "bench");
        Assert.NotEqual(0, missingSerial.Code);
        Assert.Contains("--device-id", missingSerial.Error);
        await Success("connection", "set", "--via", "lan", "--host", "desk.local", "--device-id", "TEST123", "--printerName", "bench");
        var missingCode = await Run("status", "--printerName", "bench");
        Assert.NotEqual(0, missingCode.Code);
        Assert.Contains("printer auth set", missingCode.Error);
        Assert.Contains("FABER_BAMBU_ACCESS_CODE", missingCode.Error);
        Assert.Empty(missingCode.Output);
    }

    [Fact]
    public async Task UnknownRemoveOptionLeavesTheRegistrationIntact()
    {
        await Success("add", "--printerName", "bench", "--driver", "bambu", "--via", "lan", "--host", "desk.local");
        var result = await Run("remove", "--printerName", "bench", "--dry-run");
        Assert.NotEqual(0, result.Code);
        Assert.Equal("bench", (await Success("info", "--printerName", "bench")).GetProperty("name").GetString());
    }

    [Fact]
    public async Task AddHelpExplainsWhereTheAccessCodeComesFrom()
    {
        var result = await Run("add", "--help");
        Assert.Equal(0, result.Code);
        Assert.Contains("FABER_BAMBU_ACCESS_CODE", result.Output);
    }

    [Fact]
    public async Task CanRegisterWithoutACodeAndConfigureItLater()
    {
        var result = await Run("add", "--printerName", "desk", "--driver", "bambu", "--via", "lan", "--host", "desk.local");
        Assert.Equal(0, result.Code);
        using var entry = JsonDocument.Parse(result.Output);
        Assert.False(entry.RootElement.GetProperty("hasSavedAccessCode").GetBoolean());
        Assert.Contains("printer auth set", result.Error);
        var auth = await Run("auth", "set", "--printerName", "desk");
        Assert.NotEqual(0, auth.Code);
        Assert.Contains("FABER_BAMBU_ACCESS_CODE", auth.Error);
        Assert.Empty(auth.Output);
    }

    [Fact]
    public async Task PrinterCredentialsPersistInTheSelectedHomeAcrossProcesses()
    {
        string code = Guid.NewGuid().ToString("N");
        var added = await RunWithCode(code, "printer", "add", "--printerName", "desk", "--driver", "bambu",
            "--via", "lan", "--host", "127.0.0.1", "--device-id", "TEST123");
        Assert.True(added.Code == 0, added.Error);
        Assert.DoesNotContain(code, added.Output + added.Error);
        using var printer = JsonDocument.Parse(added.Output);
        var id = printer.RootElement.GetProperty("id").GetGuid();
        var file = Path.Combine(home.FullName, "credentials.json");
        Assert.Equal(code, ReadCode(file, id));
        Assert.DoesNotContain(code, File.ReadAllText(Path.Combine(home.FullName, "printers.json")));
        await Success("rename", "--printerName", "desk", "--new-name", "office");
        Assert.Equal(code, ReadCode(file, id));

        string replacement = Guid.NewGuid().ToString("N");
        var changed = await RunWithCode(replacement, "printer", "auth", "set", "--printerName", "office");
        Assert.True(changed.Code == 0, changed.Error);
        Assert.DoesNotContain(replacement, changed.Output + changed.Error);
        Assert.Equal(replacement, ReadCode(file, id));
        await Success("remove", "--printerName", "office");
        Assert.Null(ReadCode(file, id));
    }

    private static string? ReadCode(string path, Guid id)
    {
        if (!File.Exists(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty(id.ToString("N"), out var code) ? code.GetString() : null;
    }

    [Fact]
    public async Task SingleDeviceCommandsRequireNamedTarget()
    {
        var result = await Run("status");
        Assert.NotEqual(0, result.Code);
        Assert.Contains("--printerName", result.Error);
    }

    private async Task<JsonElement> Success(params string[] args)
    {
        var result = await Run(args);
        Assert.True(result.Code == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        return json.RootElement.Clone();
    }

    private Task<(int Code, string Output, string Error)> Run(params string[] args) =>
        RunRoot(["printer", .. args]);

    private Task<(int Code, string Output, string Error)> RunRoot(params string[] args) =>
        RunWithCode(null, args);

    private async Task<(int Code, string Output, string Error)> RunWithCode(string? code, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["FABER_HOME"] = home.FullName;
        start.Environment.Remove("FABER_BAMBU_ACCESS_CODE");
        if (code is not null) start.Environment["FABER_BAMBU_ACCESS_CODE"] = code;
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "faber.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        return (process.ExitCode, await output, await error);
    }

    public void Dispose() => home.Delete(recursive: true);
}
