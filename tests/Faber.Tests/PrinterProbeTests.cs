using Faber.Drivers.Bambu;
using Faber.Registry;
using Faber.Sdk;
using Faber.Serve;
using Microsoft.Extensions.DependencyInjection;
using SuperCli;

namespace Faber.Tests;

[Collection("Access code environment")]
public sealed class PrinterProbeTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-probe-");

    [Fact]
    public async Task Broker_requires_verified_serial_and_new_report_after_credential_repair()
    {
        const string serial = "TEST123";
        const string code = "testcode";
        await using var broker = await BrokerPrinter.StartAsync(serial, code);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var app = Build(broker);
        await using var scope = app.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<PrinterRegistry>();
        var api = new PrinterApi(registry, scope.ServiceProvider.GetRequiredService<PrinterSession>(),
            new ClientGrants(home.FullName, TimeProvider.System), deadline.Token);
        var clock = new TestClock();
        var hub = new StateHub(() => registry.List(), clock);
        var printer = registry.Add("bench", "bambu", "lan", "127.0.0.1", null);

        async Task<ConnectionReading> PollAsync()
        {
            hub.Poll(api.ProbeAsync, deadline.Token);
            await hub.DrainAsync().WaitAsync(deadline.Token);
            return hub.Connection(printer);
        }

        Assert.Equal("unconfigured", (await PollAsync()).State);
        printer = registry.SetConnection("bench", "lan", "127.0.0.1", "OTHER");
        printer = registry.SetAccessCode(printer, code);
        Assert.Equal("certificateError", (await PollAsync()).Error!.Code);
        Assert.False(broker.ReceivedConnect);
        printer = registry.SetConnection("bench", "lan", "127.0.0.1", serial);
        printer = registry.SetAccessCode(printer, "wrong-code");
        Assert.Equal("authenticationFailed", (await PollAsync()).Error!.Code);
        Assert.Equal(0, broker.RequestCount);

        printer = registry.SetAccessCode(printer, code);
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","mc_percent":12}}""",
            deadline.Token, retain: true);
        var recovering = PollAsync();
        await broker.Request.Task.WaitAsync(deadline.Token);
        Assert.Equal("unknown", hub.Connection(printer).State);
        await broker.ReportAsync("""{"print":{"command":"push_status","msg":0,"gcode_state":"IDLE","mc_percent":0}}""", deadline.Token);
        Assert.Equal("online", (await recovering).State);

        var client = new Subscriber();
        hub.Apply(client, new("subscribe", "1", SubId: "both", Topics: ["printer.connection", "printer.progress"]));
        Assert.True(client.Queue.Reader.TryRead(out _));
        Assert.True(client.Queue.Reader.TryRead(out var frame));
        Assert.Equal(0, frame.Data!["progress"]!.Value.GetProperty("percent").GetInt32());

        File.Delete(Path.Combine(home.FullName, "credentials.json"));
        clock.Advance(2);
        Assert.Equal("missingCredential", (await PollAsync()).Error!.Code);
        Assert.Equal(1, broker.RequestCount);
    }

    private CliApplication Build(BrokerPrinter broker)
    {
        var builder = CliApplication.CreateBuilder();
        const string key = BambuLanDriver.DriverKey;
        builder.Services.AddSingleton(new DriverCatalog(new HashSet<string>(StringComparer.Ordinal) { key }));
        builder.Services.AddScoped(sp => new PrinterRegistry(home.FullName, null, sp.GetRequiredService<PrinterDrivers>()));
        builder.Services.AddScoped(sp => new BambuLanDriver(sp.GetRequiredService<CurrentPrinter>(),
            (host, id, credential, sections, token) => BambuLanReader.ReadObservationAsync(
                host, id, credential, broker.Port, [broker.Root], sections, token)));
        builder.Services.AddKeyedScoped<IPrinterDriver>(key, (sp, _) => sp.GetRequiredService<BambuLanDriver>());
        builder.Services.AddKeyedScoped<IPrinterProbeDriver>(key, (sp, _) => sp.GetRequiredService<BambuLanDriver>());
        return PrinterApplication.Build(builder);
    }

    public void Dispose() => home.Delete(recursive: true);
}
