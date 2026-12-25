using SuperCli;
using SuperCli.Exceptions;

namespace Faber;

// SuperCli 0.2.2 kebab-cases command parameters and parses them case-insensitively.
// Naming the local parameter printername preserves the public --printerName spelling.
internal sealed class PrinterNameFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
    {
        try
        {
            await next(context);
        }
        catch (ArgumentParseException ex) when (ex.Message == "Required argument '--printername' was not provided.")
        {
            throw new CommandExitException(1, "请用 --printerName 指定打印机别名。");
        }
    }
}
