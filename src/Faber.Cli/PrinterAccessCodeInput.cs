using System.Text;

namespace Faber;

internal sealed class PrinterAccessCodeInput(string environmentVariable, string prompt, string emptyInputError,
    string? missingStatusCredentialError = null)
{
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

        await Console.Error.WriteAsync(prompt);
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
            await Console.Error.WriteLineAsync();
        }
        string value = code.ToString();
        return string.IsNullOrWhiteSpace(value) ? throw new ArgumentException(emptyInputError) : value;
    }
}
