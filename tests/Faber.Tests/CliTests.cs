using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Faber.Tests;

public sealed class CliTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-cli-");

    [Fact]
    public async Task EmptyFleetReturnsAnEmptyArray() =>
        Assert.Empty((await Success("status")).EnumerateArray());

    [Fact]
    public async Task ExplicitEmptyPrinterNameDoesNotQueryTheWholeFleet()
    {
        var response = await Run("status", "--printerName", "");
        Assert.NotEqual(0, response.Code);
        Assert.Contains("--printerName", response.Error);
        Assert.Empty(response.Output);
    }

    [Fact]
    public async Task RemovedDriverDoesNotPreventManagingItsRegistration()
    {
        await File.WriteAllTextAsync(Path.Combine(home.FullName, "printers.json"), """
            [{"id":"de210e0e-b0dc-49b2-9f08-a3ceb32741c1","name":"desk","driver":"absent","via":"lan","host":"offline"}]
            """);
        Assert.Equal("desk", (await Success("info", "--printerName", "desk")).GetProperty("name").GetString());
        var fleet = await Run("status");
        Assert.Equal(1, fleet.Code);
        using var json = JsonDocument.Parse(fleet.Output);
        Assert.Equal("driver_unavailable", json.RootElement[0].GetProperty("error").GetProperty("code").GetString());
        await Success("rename", "--printerName", "desk", "--new-name", "old");
        await Success("remove", "--printerName", "old");
        Assert.Empty((await Success("list")).EnumerateArray());
    }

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
        var added = await Success("register", "bambu", "--printerName", "bench", "--host", "desk.local");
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
        await Success("register", "bambu", "--printerName", "bench", "--host", "desk.local");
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoonrakerStatusWorksAlongsideAnExistingBambuRegistration(bool requiresKey)
    {
        const string legacy = """
            [{"id":"de210e0e-b0dc-49b2-9f08-a3ceb32741c1","name":"old","driver":"bambu","via":"lan","host":"old.local","deviceId":"LEGACY123"}]
            """;
        await File.WriteAllTextAsync(Path.Combine(home.FullName, "printers.json"), legacy);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        const string apiKey = "moonraker-test-key";
        const string bambuCode = "bambu-only-test-code";
        var added = await RunWithCredentials(bambuCode, requiresKey ? $" {apiKey} " : null,
            ["printer", "register", "moonraker", "--printerName", "klipper", "--host", $"127.0.0.1:{port}"]);
        Assert.True(added.Code == 0, added.Error);
        Assert.DoesNotContain(apiKey, added.Output + added.Error);
        Assert.DoesNotContain(bambuCode, added.Output + added.Error);
        using var registered = JsonDocument.Parse(added.Output);
        Assert.Equal(requiresKey, registered.RootElement.GetProperty("hasSavedAccessCode").GetBoolean());
        Assert.Equal(JsonValueKind.Null, registered.RootElement.GetProperty("deviceId").ValueKind);

        string payload = requiresKey
            ? """{"result":{"eventtime":123.5,"status":{"print_stats":{"state":"printing","filename":"bracket.gcode","info":{"current_layer":17,"total_layer":63}},"display_status":{"progress":0.375},"virtual_sdcard":{"progress":0.3},"extruder":{"temperature":217.5},"heater_bed":{"temperature":59.25},"webhooks":{"state":"ready"}}}}"""
            : """{"result":{"eventtime":123.5,"status":{"print_stats":{"state":"paused","filename":"bracket.gcode"},"virtual_sdcard":{"progress":0.125},"webhooks":{"state":"ready"}}}}""";

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var startedAt = DateTimeOffset.UtcNow;
        var command = RunWithCredentials(bambuCode, requiresKey ? "wrong-moonraker-fallback" : null,
            ["printer", "status", "--printerName", "klipper", "--output", "json"]);
        var request = await ReplyToMoonrakerQuery(listener, payload, deadline.Token);
        Assert.StartsWith("GET /printer/objects/query?", request[0]);
        Assert.Contains("print_stats=state,filename,info", request[0]);
        Assert.Contains("extruder=temperature", request[0]);
        Assert.Contains("virtual_sdcard=progress", request[0]);
        Assert.Contains("webhooks=state", request[0]);
        Assert.DoesNotContain(request, line => line.Contains(bambuCode, StringComparison.Ordinal));
        var keyHeaders = request.Where(line => line.StartsWith("X-Api-Key:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (requiresKey)
            Assert.Equal(apiKey, Assert.Single(keyHeaders).Split(':', 2)[1].Trim());
        else
            Assert.Empty(keyHeaders);

        var status = await command;
        Assert.True(status.Code == 0, status.Error);
        using var actual = JsonDocument.Parse(status.Output);
        string observedAt = actual.RootElement.GetProperty("observedAt").GetString()!;
        Assert.InRange(DateTimeOffset.ParseExact(observedAt, "O", CultureInfo.InvariantCulture), startedAt, DateTimeOffset.UtcNow);
        string expected = requiresKey
            ? $$"""{"printerName":"klipper","source":"lan","observedAt":"{{observedAt}}","state":"printing","jobName":"bracket.gcode","progressPercent":38,"layer":17,"totalLayers":63,"remainingMinutes":null,"nozzleCelsius":217.5,"bedCelsius":59.25,"jobId":null,"deviceTaskId":null}"""
            : $$"""{"printerName":"klipper","source":"lan","observedAt":"{{observedAt}}","state":"paused","jobName":"bracket.gcode","progressPercent":13,"layer":null,"totalLayers":null,"remainingMinutes":null,"nozzleCelsius":null,"bedCelsius":null,"jobId":null,"deviceTaskId":null}""";
        using var wanted = JsonDocument.Parse(expected);
        Assert.True(JsonElement.DeepEquals(wanted.RootElement, actual.RootElement), status.Output);
        var bambu = await Success("info", "--printerName", "old");
        Assert.Equal("de210e0e-b0dc-49b2-9f08-a3ceb32741c1", bambu.GetProperty("id").GetString());
        Assert.Equal("LEGACY123", bambu.GetProperty("deviceId").GetString());
    }

    [Theory]
    [InlineData("200 OK", "{\"result\":{\"status\":{}}}", "缺少状态数据")]
    [InlineData("401 Unauthorized", "{}", "API Key")]
    public async Task MoonrakerStatusExplainsAnUnavailableOrUnauthorizedPrinter(string httpStatus, string payload, string error)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await Success("register", "moonraker", "--printerName", "klipper", "--host", $"http://127.0.0.1:{port}");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var command = Run("status", "--printerName", "klipper");
        await ReplyToMoonrakerQuery(listener, payload, deadline.Token, httpStatus);

        var result = await command;
        Assert.NotEqual(0, result.Code);
        Assert.Contains(error, result.Error);
        Assert.Empty(result.Output);
    }

    private static async Task<List<string>> ReplyToMoonrakerQuery(TcpListener listener, string payload,
        CancellationToken cancellationToken, string httpStatus = "200 OK")
    {
        using var peer = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        var lines = new List<string>();
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
            lines.Add(line);

        var body = Encoding.UTF8.GetBytes(payload);
        var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {httpStatus}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        return lines;
    }

    [Fact]
    public async Task UnknownRemoveOptionLeavesTheRegistrationIntact()
    {
        await Success("register", "bambu", "--printerName", "bench", "--host", "desk.local");
        var result = await Run("remove", "--printerName", "bench", "--dry-run");
        Assert.NotEqual(0, result.Code);
        Assert.Equal("bench", (await Success("info", "--printerName", "bench")).GetProperty("name").GetString());
    }

    [Fact]
    public async Task BambuRegistrationHelpExplainsWhereTheAccessCodeComesFrom()
    {
        var result = await Run("register", "bambu", "--help");
        Assert.Equal(0, result.Code);
        Assert.Contains("--device-id", result.Output);
        Assert.Contains("FABER_BAMBU_ACCESS_CODE", result.Output);
    }

    [Fact]
    public async Task CanRegisterWithoutACodeAndConfigureItLater()
    {
        var result = await Run("register", "bambu", "--printerName", "desk", "--host", "desk.local");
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
        var added = await RunWithCode(code, "printer", "register", "bambu", "--printerName", "desk", "--host", "127.0.0.1", "--device-id", "TEST123");
        Assert.True(added.Code == 0, added.Error);
        Assert.DoesNotContain(code, added.Output + added.Error);
        using var printer = JsonDocument.Parse(added.Output);
        var id = printer.RootElement.GetProperty("id").GetGuid();
        var file = Path.Combine(home.FullName, "credentials.json");
        Assert.Equal(code, ReadCode(file, id));
        Assert.DoesNotContain(code, await File.ReadAllTextAsync(Path.Combine(home.FullName, "printers.json")));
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

    [Theory]
    [InlineData("info")]
    [InlineData("inspect")]
    [InlineData("remove")]
    public async Task SingleDeviceCommandsRequireNamedTarget(string command)
    {
        var result = await Run(command);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("--printerName", result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("printer")]
    [InlineData("printer list")]
    [InlineData("printer register")]
    [InlineData("printer auth")]
    [InlineData("printer connection")]
    [InlineData("printer camera")]
    [InlineData("bambu")]
    [InlineData("bambu ams")]
    [InlineData("moonraker")]
    public async Task GroupsAndListDoNotAdvertisePrinterName(string path)
    {
        var result = await RunRoot([.. path.Split(' ', StringSplitOptions.RemoveEmptyEntries), "--help"]);
        Assert.Equal(0, result.Code);
        Assert.DoesNotMatch(@"(?im)^\s+--printername\b", result.Output);
        Assert.DoesNotContain("--printer-name", result.Output);
    }

    [Theory]
    [InlineData("printer camera live")]
    [InlineData("printer camera snapshot")]
    [InlineData("printer watch")]
    [InlineData("printer set")]
    [InlineData("printer invoke")]
    [InlineData("printer status")]
    [InlineData("printer info")]
    [InlineData("printer inspect")]
    [InlineData("printer rename")]
    [InlineData("printer remove")]
    [InlineData("printer connection set")]
    [InlineData("printer auth set")]
    [InlineData("printer register bambu")]
    [InlineData("printer register moonraker")]
    [InlineData("bambu ams list")]
    [InlineData("moonraker server-info")]
    public async Task TargetedCommandHelpShowsCanonicalPrinterName(string path)
    {
        var result = await RunRoot([.. path.Split(' '), "--help"]);
        Assert.Equal(0, result.Code);
        Assert.Matches(@"(?m)^  --printerName\s+<", result.Output);
        Assert.DoesNotContain("--printername", result.Output);
        Assert.DoesNotContain("--printer-name", result.Output);
    }

    [Theory]
    [InlineData("bambu", "FABER_BAMBU_ACCESS_CODE")]
    [InlineData("moonraker", "FABER_MOONRAKER_API_KEY")]
    public async Task RegistrationHelpDescribesTheDriversOwnOptions(string driver, string credential)
    {
        var result = await Run("register", driver, "--help");
        Assert.Equal(0, result.Code);
        Assert.Contains(credential, result.Output);
        Assert.Contains("--host", result.Output);
        Assert.Contains("--prompt", result.Output);
        Assert.DoesNotContain("--driver", result.Output);
        Assert.DoesNotContain("--via", result.Output);
        if (driver == "moonraker")
            Assert.DoesNotContain("--device-id", result.Output);
    }

    [Theory]
    [InlineData("printer register bambu --host localhost")]
    [InlineData("printer set")]
    [InlineData("printer invoke")]
    [InlineData("printer camera live")]
    [InlineData("printer camera snapshot")]
    [InlineData("printer watch")]
    [InlineData("printer register moonraker --host localhost")]
    [InlineData("printer auth set")]
    [InlineData("bambu ams list")]
    [InlineData("moonraker server-info")]
    public async Task MissingTargetErrorsUseTheCanonicalOption(string invocation)
    {
        var result = await RunRoot(invocation.Split(' '));
        Assert.NotEqual(0, result.Code);
        Assert.Contains("--printerName", result.Error);
        Assert.DoesNotContain("--printer-name", result.Error);
    }

    [Theory]
    [InlineData("add --printerName desk --driver bambu --via lan --host example.local")]
    [InlineData("register bambu --printerName desk --host example.local --driver bambu")]
    [InlineData("register bambu --printerName desk --host example.local --via lan")]
    [InlineData("register moonraker --printerName desk --host example.local --device-id SERIAL")]
    [InlineData("register bambu --printerName desk --host example.local unexpected")]
    [InlineData("list --printerName desk")]
    public async Task InvalidRegistryArgumentsDoNotCreatePrinters(string invocation)
    {
        var result = await Run(invocation.Split(' '));
        Assert.NotEqual(0, result.Code);
        Assert.Empty((await Success("list")).EnumerateArray());
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("camera --help")]
    public async Task CameraGroupExplainsOnlyActionsWithoutATarget(string command)
    {
        var result = await Run(command.Split(' '));
        Assert.Equal(0, result.Code);
        Assert.Contains("snapshot", result.Output);
        Assert.Contains("live", result.Output);
        Assert.Contains("inspect", result.Output);
        Assert.Contains("cameras", result.Output);
        Assert.DoesNotMatch(@"(?m)^\s+list\s", result.Output);
        Assert.Empty(home.EnumerateFiles());
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("live")]
    public async Task CameraHelpExplainsBinaryOutput(string action)
    {
        var result = await Run("camera", action, "--help", "--output", "json");
        Assert.Equal(0, result.Code);
        Assert.Contains("H.264", result.Output);
        Assert.Contains("标准输出", result.Output);
        Assert.Contains(action == "snapshot" ? " > frame.h264" : " | ffplay", result.Output);
        Assert.Contains("--camera", result.Output);
        Assert.DoesNotMatch(@"(?m)^  --(save|output)\b", result.Output);
        Assert.Empty(result.Error);
    }

    [Theory]
    [InlineData("--output json printer camera snapshot", "--output")]
    [InlineData("printer --output markdown camera live", "--output")]
    [InlineData("printer camera snapshot --output markdown", "--output")]
    [InlineData("printer camera live --output json", "--output")]
    [InlineData("printer camera live --output raw", "--output")]
    [InlineData("--output --help printer camera live", "--output")]
    [InlineData("printer --output -h camera snapshot", "--output")]
    [InlineData("printer camera --output -? live", "--output")]
    [InlineData("printer camera live --output --help", "--output")]
    [InlineData("printer camera snapshot --output yaml --help", "--output")]
    [InlineData("printer camera snapshot --save before.jpg", "--save")]
    [InlineData("printer camera live --save old", "--save")]
    [InlineData("printer camera snapshot --camera cameras/4 --save", "--save")]
    [InlineData("printer camera snapshot --save=before.jpg", "--save")]
    public async Task CameraRejectsTextAndSaveBeforeLookingUpPrinter(string command, string option)
    {
        var result = await RunRoot([.. command.Split(' '), "--printerName", "missing"]);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains(option, result.Error);
        Assert.Contains("管道", result.Error);
        Assert.Empty(home.EnumerateFiles());
    }

    [Fact]
    public async Task CameraDistinguishesPrinterNameFromRemovedOption()
    {
        var result = await Run("camera", "snapshot", "--printerName", "--save");
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains("找不到已登记的打印机", result.Error);
        Assert.Contains("--save", result.Error);
    }

    [Fact]
    public async Task CameraListingIsNotACommand()
    {
        var result = await Run("camera", "list");
        Assert.NotEqual(0, result.Code);
    }

    [Theory]
    [InlineData("set", "--property speedPercent --value 30")]
    [InlineData("invoke", "--action jog --arg deltaMm=-10")]
    public async Task ReadOnlyDriverRefusesControlWithoutConnecting(string command, string options)
    {
        await Success("register", "moonraker", "--printerName", "desk", "--host", "127.0.0.1:1");
        var result = await Run([command, "--printerName", "desk", "--target", "fixture", .. options.Split(' ')]);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        using var json = JsonDocument.Parse(result.Error);
        Assert.Equal("notSent", json.RootElement.GetProperty("outcome").GetString());
        Assert.Contains("不支持", json.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task NativeBambuControlReportsMissingSerialBeforeConnecting()
    {
        await Success("register", "bambu", "--printerName", "desk", "--host", "localhost");
        var result = await Run("set", "--printerName", "desk", "--target", "bed", "--property", "targetCelsius", "--value", "0");
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        using var json = JsonDocument.Parse(result.Error);
        Assert.Equal("notSent", json.RootElement.GetProperty("outcome").GetString());
        Assert.Contains("--device-id", json.RootElement.GetProperty("message").GetString());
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

    private Task<(int Code, string Output, string Error)> RunWithCode(string? code, params string[] args) =>
        RunWithCredentials(code, null, args);

    private async Task<(int Code, string Output, string Error)> RunWithCredentials(string? code, string? apiKey, string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["FABER_HOME"] = home.FullName;
        start.Environment.Remove("FABER_BAMBU_ACCESS_CODE");
        start.Environment.Remove("FABER_MOONRAKER_API_KEY");
        if (code is not null) start.Environment["FABER_BAMBU_ACCESS_CODE"] = code;
        if (apiKey is not null) start.Environment["FABER_MOONRAKER_API_KEY"] = apiKey;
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
