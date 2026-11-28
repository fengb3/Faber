using System.Text;
using Faber.Registry;

namespace Faber;

internal static class LanAccessCode
{
    public static string? FromEnvironment()
    {
        string? configured = Environment.GetEnvironmentVariable("FABER_BAMBU_ACCESS_CODE");
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    public static string ForStatus(PrinterRegistry registry, RegisteredPrinter printer) =>
        registry.GetSavedAccessCode(printer) ?? FromEnvironment() ?? throw new InvalidOperationException(
            "这台打印机尚无可用的访问码。请运行 printer auth set --printerName <别名> 保存，或设置 FABER_BAMBU_ACCESS_CODE。");

    public static async Task<string> PromptAsync(CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException("隐藏输入需要交互终端。脚本请通过环境变量 FABER_BAMBU_ACCESS_CODE 提供访问码。");

        Console.Error.Write("请输入机身网络设置中显示的 LAN 访问码，按回车确认（输入隐藏）：");
        var code = new StringBuilder();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(50, cancellationToken);
                    continue;
                }
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace && code.Length > 0) code.Length--;
                if (!char.IsControl(key.KeyChar)) code.Append(key.KeyChar);
            }
        }
        finally
        {
            Console.Error.WriteLine();
        }
        string value = code.ToString();
        return string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("LAN 访问码不能为空。") : value;
    }
}
