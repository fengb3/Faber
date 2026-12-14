using Faber.Sdk;
using SuperCli;
using SuperCli.Exceptions;

namespace Faber;

// SuperCli binds scalar strings. Collect each occurrence before binding and reject ambiguous writes.
internal sealed class JobArgumentFilter : ICommandFilter
{
    public Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
    {
        var args = context.Arguments;
        var values = Collect(args, context.CommandDepth);
        if (!values.ContainsKey("--printerName"))
            throw new CommandExitException(1, "请用 --printerName 指定打印机别名。");
        List<string> normalized = [.. args.AsSpan(0, context.CommandDepth)];
        foreach (var pair in values)
        {
            normalized.Add(pair.Key);
            if (pair.Value.Count > 0) normalized.Add(string.Join('\n', pair.Value));
        }
        context.Arguments = normalized.ToArray();
        return next(context);
    }

    private static Dictionary<string, List<string>> Collect(string[] args, int start)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        int i = start;
        while (i < args.Length)
        {
            string key = args[i++];
            if (!key.StartsWith("--", StringComparison.Ordinal) || key == "--")
                throw new CommandExitException(1, $"无效的任务参数 {key}。");
            bool repeated = key.Equals("--filament", StringComparison.OrdinalIgnoreCase) || key.Equals("--option", StringComparison.OrdinalIgnoreCase);
            if (!values.TryAdd(key, []) && !repeated)
                throw new CommandExitException(1, $"参数 {key} 只能指定一次。");
            if (key.ToLowerInvariant() is "--print" or "--allow-color-mismatch" or "--clear") continue;
            if (i >= args.Length || InvalidValue(args[i]))
                throw new CommandExitException(1, $"请为 {key} 指定有效值。");
            values[key].Add(args[i++]);
        }
        return values;
    }

    private static bool InvalidValue(string value) => string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal) || value.Any(char.IsControl);

    internal static JobSetting[] Settings(string? input)
    {
        if (input is null) return [];
        var names = new HashSet<string>(StringComparer.Ordinal);
        return input.Split('\n').Select(item =>
        {
            int equals = item.IndexOf('=');
            if (equals <= 0 || equals == item.Length - 1 || !names.Add(item[..equals]))
                throw new ArgumentException($"重复或无效的设置 {item}，请用 名称=值。");
            return new JobSetting(item[..equals], item[(equals + 1)..]);
        }).ToArray();
    }
}
