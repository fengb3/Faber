using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Registry;
using Faber.Sdk;
using SuperCli;
using SuperCli.Exceptions;

namespace Faber;

// SuperCli accepts repeated string options and ignores tokens after "--".
// A write must identify exactly one printer, one target and one requested change.
internal sealed class PrinterControlFilter : ICommandFilter
{
    public Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
    {
        var args = context.Arguments.AsSpan(context.CommandDepth);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!seen.Add(args[i]) || args[i] == "--" || i + 1 == args.Length
                || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CommandExitException(1, "每个控制选项只能指定一次，且必须带值。请用 --help 查看示例。");
        }
        string[] required = context.Arguments[context.CommandDepth - 1].Equals("set", StringComparison.OrdinalIgnoreCase)
            ? ["--printerName", "--target", "--property", "--value"]
            : ["--printerName", "--target", "--action", "--arg"];
        if (required.FirstOrDefault(option => !seen.Contains(option)) is { } missing)
            throw new CommandExitException(1, $"请指定 {missing}。");
        if (seen.Count != required.Length)
            throw new CommandExitException(1, "控制命令包含多余的参数，请用 --help 查看示例。");
        return next(context);
    }
}

internal sealed record ControlOutput(
    string PrinterName, string Target, string Operation, string Name, string? Argument, string Value,
    string Outcome, string Source, string Message, string? Command, ControlField[]? Fields, ControlReadback? Readback);

[JsonSerializable(typeof(ControlOutput))]
internal sealed partial class ControlJson : JsonSerializerContext;

internal static class PrinterControl
{
    private static readonly ControlJson Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    });

    internal static async Task<int> RunAsync(PrinterSession session, RegisteredPrinter printer,
        PrinterControlRequest request, bool markdown, CancellationToken token)
    {
        // Capture the device evidence before the scope is disposed. A teardown failure
        // or cancellation cannot undo an action the printer already accepted.
        PrinterControlResult? reply = null;
        int? failure = null;
        try
        {
            await session.RunAsync(printer, async (bound, ct) => reply = await ExecuteAsync(bound, request, ct), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            reply ??= Unknown();
            reply = reply with { Message = reply.Message + " 已取消等待，请勿直接重发。" };
            failure = 130;
        }
        catch (InvalidOperationException) when (reply is not null)
        {
            reply = reply with { Message = reply.Message + " 驱动清理失败，请勿直接重发。" };
            failure = 1;
        }
        catch (MissingPrinterDriverException ex)
        {
            reply = new("notSent", "driver", "驱动未发送。" + ex.Message);
        }
        return Write(printer.Name, request, reply ?? Unknown(), markdown, failure);
    }

    private static async Task<PrinterControlResult> ExecuteAsync(BoundPrinter bound, PrinterControlRequest request,
        CancellationToken token)
    {
        if (bound.Control is not { } driver)
            return new("notSent", "driver", "驱动未发送。当前驱动不支持部件控制。");
        try
        {
            var result = await driver.ExecuteAsync(request, token);
            return Sanitize(result, bound.Current);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // A plugin can fail after sending. Its exceptions may contain authentication data.
            return Unknown();
        }
    }

    private static PrinterControlResult Unknown() =>
        new("unknown", "driver", "执行结果未知。驱动未返回有效回执，请先核对打印机状态。");

    private static PrinterControlResult Sanitize(PrinterControlResult? result, CurrentPrinter current)
    {
        if (result?.Outcome is not ("accepted" or "rejected" or "unknown" or "notSent")
            || result.Source is not ("driver" or "transport" or "printer") || string.IsNullOrWhiteSpace(result.Message)
            || (result.Outcome is "accepted" or "rejected" && result.Source != "printer"))
            return Unknown();

        string Safe(string value) => current.ContainsCredential(value) ? "已省略认证数据" : value;
        string? Optional(string? value) => value is null ? null : Safe(value);
        var reading = result.Readback;
        return result with
        {
            Message = Safe(result.Message),
            Command = Optional(result.Command),
            Fields = result.Fields?.Select(field => new ControlField(Safe(field.Name), Safe(field.Value))).ToArray(),
            Readback = reading is null ? null : new(Optional(reading.Actual), reading.Matches, Optional(reading.ObservedAt))
        };
    }

    private static int Write(string printerName, PrinterControlRequest request, PrinterControlResult result, bool markdown, int? failure)
    {
        var output = new ControlOutput(printerName, request.Target, request.Operation, request.Name, request.Argument,
            request.Value, result.Outcome, result.Source, result.Message, result.Command, result.Fields, result.Readback);
        string json = JsonSerializer.Serialize(output, Json.ControlOutput);
        int exit = failure ?? (output.Outcome == "accepted" ? 0 : 1);
        var writer = exit == 0 ? Console.Out : Console.Error;
        if (markdown)
        {
            string summary = output.Outcome switch
            {
                "notSent" => "驱动未发送",
                "rejected" => "打印机拒绝",
                "accepted" => "设备已接受",
                _ => "执行结果未知"
            };
            writer.WriteLine($"## {summary}\n\n```json\n{json}\n```");
        }
        else writer.WriteLine(json);
        return exit;
    }
}
