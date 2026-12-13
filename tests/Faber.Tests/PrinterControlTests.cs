using System.Text.Json;
using Faber.Sdk;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Printer scope output")]
public sealed class PrinterControlTests : IDisposable
{
    private const string Key = "moonraker/lan";
    private const string Secret = "fake-code-5789";
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-controls-");
    private readonly List<PrinterControlRequest> requests = [];

    [Fact]
    public async Task AcceptedSettingReturnsActualReadingEvenOnMismatch()
    {
        var result = await Run(new("accepted", "printer", "设备已接受，尚未读回目标值。", "set_fan",
            Readback: new("20", false, "2026-12-13T10:00:00.0000000+08:00")),
            "set --target fans/left --property speedPercent --value 30");
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        Assert.Equal(new("set", "fans/left", "speedPercent", "30"), Assert.Single(requests));
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal("accepted", root.GetProperty("outcome").GetString());
        Assert.Equal("fans/left", root.GetProperty("target").GetString());
        Assert.False(root.GetProperty("readback").GetProperty("matches").GetBoolean());
        Assert.Equal("20", root.GetProperty("readback").GetProperty("actual").GetString());
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("rejected")]
    [InlineData("notSent")]
    public async Task FailedActionIsNotRetriedAndOnlyWritesToStandardError(string outcome)
    {
        string source = outcome == "notSent" ? "driver" : "printer";
        var result = await Run(new(outcome, source, "设备诊断", "xyz_ctrl",
            [new("errno", "-42"), new("reason", "设备忙")]),
            "invoke --target motion/y --action jog --arg deltaMm=-10");
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.Equal(new("invoke", "motion/y", "jog", "-10", "deltaMm"), Assert.Single(requests));
        using var json = JsonDocument.Parse(result.Error);
        var root = json.RootElement;
        Assert.Equal(outcome, root.GetProperty("outcome").GetString());
        Assert.Equal(source, root.GetProperty("source").GetString());
        Assert.Equal("xyz_ctrl", root.GetProperty("command").GetString());
        Assert.Equal("errno", root.GetProperty("fields")[0].GetProperty("name").GetString());
        Assert.Equal("-42", root.GetProperty("fields")[0].GetProperty("value").GetString());
        Assert.Equal("设备忙", root.GetProperty("fields")[1].GetProperty("value").GetString());
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("driver")]
    public async Task OnlyThePrinterCanConfirmAcceptance(string source)
    {
        var result = await Run(new("accepted", source, "已投递。"),
            "invoke --target motion/y --action jog --arg deltaMm=1");
        Assert.Equal(1, result.Code);
        Assert.Single(requests);
        Assert.Empty(result.Output);
        using var json = JsonDocument.Parse(result.Error);
        Assert.Equal("unknown", json.RootElement.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("markdown")]
    public async Task RedactsCredentialsInTheEntireDriverReply(string format)
    {
        var result = await Run(new("rejected", "printer", "打印机拒绝 " + Secret, Secret,
            [new(Secret, Secret), new("errno", "-42")], new(Secret, null, Secret)),
            $"set --target bed --property targetCelsius --value 0 --output {format}");
        Assert.DoesNotContain(Secret, result.Output + result.Error);
        Assert.Contains("-42", result.Error);
        Assert.Contains("errno", result.Error);
        if (format == "markdown")
            Assert.Contains("打印机拒绝", result.Error);
    }

    [Theory]
    [InlineData("invoke --target motion/y --action jog --arg deltaMm=-10 --arg deltaMm=10")]
    [InlineData("invoke --target motion/y --action jog --arg deltaMm=")]
    [InlineData("invoke --target motion/y --action jog --arg =10")]
    [InlineData("invoke --target motion/y --action jog --arg x=10=y")]
    [InlineData("set --target bed --property targetCelsius --value 0 --VALUE 50")]
    [InlineData("set --target bed --property targetCelsius --value 0 --printerName bench")]
    [InlineData("set --target bed --property targetCelsius --value 0 -- --value 50")]
    public async Task RejectsAmbiguousOptionsBeforeDispatch(string command)
    {
        var result = await Run(new("accepted", "printer", "设备已接受"), command);
        Assert.Empty(requests);
        Assert.NotEqual(0, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains("--", result.Error);
    }

    [Fact]
    public async Task UnexpectedPluginFailureDoesNotSuggestTheRequestWasUnsent()
    {
        var result = await Run(null, "invoke --target motion/z --action jog --arg deltaMm=1");
        Assert.Single(requests);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.DoesNotContain(Secret, result.Error);
        using var json = JsonDocument.Parse(result.Error);
        Assert.Equal("unknown", json.RootElement.GetProperty("outcome").GetString());
    }

    private async Task<(int Code, string Output, string Error)> Run(PrinterControlResult? reply, string command)
    {
        var registry = ManagedDrivers.Registry(home.FullName);
        registry.Add("bench", "moonraker", "lan", "localhost", null, Secret);
        var builder = CliApplication.CreateBuilder();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { Key }));
        builder.Services.AddKeyedSingleton(Key, ManagedDrivers.BuiltIn.Resolve("moonraker", "lan").Driver);
        builder.Services.AddKeyedScoped<IPrinterControlDriver>(Key, (provider, _) =>
            new Controller(provider.GetRequiredService<CurrentPrinter>(), requests, reply));
        await using var app = PrinterApplication.Build(builder);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            string[] args = command.Split(' ');
            int code = await app.RunAsync(["printer", args[0], "--printerName", "bench", .. args.Skip(1)]);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }

    private sealed class Controller(ICurrentPrinter current, List<PrinterControlRequest> calls,
        PrinterControlResult? reply) : IPrinterControlDriver
    {
        public Task<PrinterControlResult> ExecuteAsync(PrinterControlRequest request, CancellationToken cancellationToken)
        {
            calls.Add(request);
            string? credential = current.ReadCredential(Key);
            return Task.FromResult(reply ?? throw new IOException(credential));
        }
    }

    public void Dispose() => home.Delete(recursive: true);
}
