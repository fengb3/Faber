using Faber.Registry;
using Faber.Sdk;

namespace Faber;

internal sealed class CurrentPrinter(PrinterRegistry registry, PrinterDrivers drivers) : ICurrentPrinter
{
    private RegisteredPrinter? selected;
    private bool savedCredentialsOnly;
    private readonly Lock gate = new();
    private readonly HashSet<string> issuedCredentials = new(StringComparer.Ordinal);

    public void Bind(RegisteredPrinter printer, string? expectedDriverKey = null, bool savedOnly = false)
    {
        if (expectedDriverKey is not null) CheckDriver(printer, expectedDriverKey);
        lock (gate)
        {
            if (selected is not null) throw new InvalidOperationException("此作用域已绑定打印机。");
            selected = printer;
            savedCredentialsOnly = savedOnly;
        }
    }

    private RegisteredPrinter Require(string expectedDriverKey)
    {
        RegisteredPrinter printer;
        lock (gate) printer = selected ?? throw new InvalidOperationException("请先选择本次命令要查询的打印机。");
        CheckDriver(printer, expectedDriverKey);
        return printer;
    }

    private static void CheckDriver(RegisteredPrinter printer, string expectedDriverKey)
    {
        var key = PrinterDrivers.Key(printer.Driver, printer.Via);
        if (key != expectedDriverKey)
            throw new ArgumentException($"打印机 {printer.Name} 使用 {key}，该命令需要 {expectedDriverKey}。");
    }

    public PrinterTarget GetTarget(string expectedDriverKey)
    {
        var p = Require(expectedDriverKey);
        return new(p.Name, new(p.Host, p.DeviceId));
    }

    public string? ReadCredential(string expectedDriverKey)
    {
        var p = Require(expectedDriverKey);
        // A service process observes many unrelated registrations, including future additions.
        var input = savedCredentialsOnly ? null : drivers.Resolve(p.Driver, p.Via).AccessCodeInput;
        var saved = registry.GetSavedAccessCode(p);
        var value = input is null ? saved : input.ReadForStatus(saved);
        if (!string.IsNullOrWhiteSpace(value))
        {
            lock (gate) issuedCredentials.Add(value.Trim());
        }
        return value;
    }

    internal string SafeError(string message)
    {
        return ContainsCredential(message) ? "打印机查询失败。驱动错误中含有认证数据，已省略。" : message;
    }

    internal bool ContainsCredential(string message)
    {
        lock (gate)
            return issuedCredentials.Any(s => message.Contains(s, StringComparison.Ordinal));
    }
}
