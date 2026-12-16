extern alias BambuPlugin;

using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using Faber.Drivers.Bambu;
using Faber.Sdk;

namespace Faber.Tests;

[CollectionDefinition("Bambu command output", DisableParallelization = true)]
public class BambuCommandOutputCollection;

[Collection("Bambu command output")]
public sealed class BambuCommandOutputTests
{
    [Theory]
    [InlineData("json")]
    [InlineData("markdown")]
    public async Task AmsListPreservesSlotsAndMissingValuesInSelectedFormat(string format)
    {
        var reports = new BambuReports();
        var report = """{"print":{"msg":1,"ams":{"ams":[{"id":"0","tray":[{"id":"0","tray_type":"PETG"},{"id":"1"}]}]}}}""";
        reports.Merge(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(report)), DateTimeOffset.UtcNow);
        var driver = new BambuLanDriver(new FixedPrinter("test"), (_, _, _, sections, _) => Task.FromResult(sections is null ? reports.ObserveProbe() : reports.Observe(sections)));
        var formatter = new BambuPlugin::SuperCli.OutputFormatterImpl(new() { OutputFormat = format });
        var command = new BambuCommands.AmsCommands(driver, new CommandHost(), formatter);
        using var output = new StringWriter();
        var previous = Console.Out;
        try
        {
            Console.SetOut(output);
            await command.List("bench", default);
        }
        finally
        {
            Console.SetOut(previous);
        }

        var text = output.ToString();
        if (format == "json")
        {
            var expected = JsonNode.Parse("""
                {"coverage":"partial","units":[{"id":"ams-0","slots":[
                  {"id":"ams-0/slot-0","occupied":null,"material":"PETG"},
                  {"id":"ams-0/slot-1","occupied":null,"material":null}]}]}
                """);
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(text)), text);
        }
        else
        {
            Assert.StartsWith("#", text.TrimStart());
            Assert.Contains("partial", text);
            Assert.Matches(@"(?m)^\| *ams-0/slot-0 *\| *\| *PETG *\|", text);
            Assert.Matches(@"(?m)^\| *ams-0/slot-1 *\| *\| *\|", text);
            Assert.Contains("空白", text);
        }
    }

    private sealed class CommandHost : IPrinterCommandHost
    {
        public void SelectPrinter(string driverKey, string printerName) { }

        public Task RegisterAsync(string driverKey, string printerName, PrinterConnection connection, bool prompt,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
