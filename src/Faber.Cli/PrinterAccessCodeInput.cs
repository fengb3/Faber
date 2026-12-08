using System.Text;

namespace Faber;

internal sealed class PrinterAccessCodeInput(string environmentVariable, string prompt, string emptyInputError,
    string? missingStatusCredentialError = null)
{
    public static PrinterAccessCodeInput BambuLan { get; } = new(
        "FABER_BAMBU_ACCESS_CODE",
        "请输入机身网络设置中显示的 LAN 访问码，按回车确认（输入隐藏）：",
        "LAN 访问码不能为空。",
        "这台打印机尚无可用的访问码。请运行 printer auth set --printerName <别名> 保存，或设置 FABER_BAMBU_ACCESS_CODE。");

    public static PrinterAccessCodeInput Moonraker { get; } = new(
        "FABER_MOONRAKER_API_KEY",
        "请输入 Moonraker API Key，按回车确认（输入隐藏）：",
        "Moonraker API Key 不能为空。");

    public bool RequiredForStatus => missingStatusCredentialError is not null;

    public string? ReadAccessCodeFromEnvironment()
    {
        string? configured = Environment.GetEnvironmentVariable(environmentVariable);
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    public string? ReadForStatus(string? savedAccessCode)
    {
        string? accessCode = savedAccessCode ?? ReadAccessCodeFromEnvironment();
        if (accessCode is null && missingStatusCredentialError is not null)
            throw new InvalidOperationException(missingStatusCredentialError);

        return accessCode;
    }

    public async Task<string> PromptForAccessCodeAsync(CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException($"隐藏输入需要交互终端。脚本请通过环境变量 {environmentVariable} 提供访问码。");

        Console.Error.Write(prompt);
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
        return string.IsNullOrWhiteSpace(value) ? throw new ArgumentException(emptyInputError) : value;
    }
}
