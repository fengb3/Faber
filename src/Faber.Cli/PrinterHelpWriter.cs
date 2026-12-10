using System.Text;

namespace Faber;

// SuperCli writes the whole command help block with one WriteLine in both dispatch modes.
internal sealed class PrinterHelpWriter(TextWriter output) : TextWriter
{
    public override Encoding Encoding => output.Encoding;
    public override void Write(char value) => output.Write(value);
    public override void Write(string? value) => output.Write(value);
    public override void Flush() => output.Flush();

    public override void WriteLine(string? value)
    {
        if (value is not null && value.Contains("Usage:", StringComparison.Ordinal)
            && value.Contains("\nOptions:", StringComparison.Ordinal))
        {
            // Standalone help uses the parameter name as its placeholder, merged plugin help uses its type.
            value = value.Replace("\n  --printername <printername>", "\n  --printerName <printerName>", StringComparison.Ordinal)
                .Replace("\n  --printername <", "\n  --printerName <", StringComparison.Ordinal);
        }
        output.WriteLine(value);
    }
}
