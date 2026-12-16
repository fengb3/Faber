using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Faber.Registry;
using Microsoft.AspNetCore.Http;

namespace Faber.Serve;

internal sealed class CameraHttp(PrinterRegistry registry, PrinterSession session, CancellationToken stopping)
{
    private readonly CameraRelay relay = new(registry, session, stopping);
    private int requests;

    internal static string? Path(Guid id, string lens)
    {
        if (!CameraFrameValidation.IsCameraId(lens)) return null;
        var name = lens["cameras/".Length..];
        if (name.Length > 128 || name is "." or ".." || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return null;
        return $"/api/v1/printers/{id:D}/cameras/{name}";
    }

    internal async Task ServeAsync(HttpContext context, string id, string name, string operation)
    {
        string lens = "cameras/" + name;
        if (context.Request.QueryString.HasValue || !Guid.TryParseExact(id, "D", out var key) || Path(key, lens) is null)
        {
            await PrinterApi.ErrorAsync(context, 400, "invalid_request", "镜头请求无效。");
            return;
        }
        var printer = registry.List().FirstOrDefault(p => p.Id == key);
        if (printer is null)
        {
            await PrinterApi.ErrorAsync(context, 404, "printer_not_found", "找不到已登记的打印机。");
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted);
        var token = lifetime.Token;
        int count = Interlocked.Increment(ref requests);
        try
        {
            if (count <= 32)
            {
                if (operation == "snapshot")
                {
                    lifetime.CancelAfter(TimeSpan.FromSeconds(25));
                    var frame = await relay.SnapshotAsync(printer, lens, token);
                    token.ThrowIfCancellationRequested();
                    context.Response.ContentType = "video/h264";
                    context.Response.Headers["X-Observed-At"] = frame.ObservedAt;
                    context.Response.ContentLength = frame.Bytes.Length;
                    await context.Response.Body.WriteAsync(frame.Bytes, token);
                    return;
                }
                if (await relay.WatchAsync(printer, lens, reader => StreamAsync(context, printer, reader, token), token))
                    return;
            }
            await PrinterApi.ErrorAsync(context, 429, "camera_busy", "相机连接已满，请稍后重试。");
        }
        catch (Exception) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.ContentLength = null;
            await PrinterApi.ErrorAsync(context, 503, "camera_unavailable", "镜头不可用，请检查当前镜头和局域网实况。");
        }
        finally
        {
            Interlocked.Decrement(ref requests);
        }
    }

    private async Task StreamAsync(HttpContext context, RegisteredPrinter printer, ChannelReader<MediaFrame?> reader,
        CancellationToken token)
    {
        string boundary = $"faber-{Guid.NewGuid():N}";
        var response = context.Response;
        var frame = await reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), token);
        response.ContentType = $"multipart/mixed; boundary={boundary}";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!relay.Current(printer)) throw new IOException("打印机连接已更改。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await WritePartAsync(response.Body, boundary, frame, timeout.Token);
            frame = await reader.ReadAsync(token);
        }
    }

    private static async Task WritePartAsync(Stream output, string boundary, MediaFrame? frame, CancellationToken token)
    {
        byte[] data = frame?.Bytes ?? "{\"state\":\"reconnecting\"}"u8.ToArray();
        string kind = frame?.Key == true ? "key" : "delta";
        string type = frame is null ? "application/json" :
            $"video/h264\r\nX-Observed-At: {frame.ObservedAt}\r\nX-Frame-Type: {kind}";
        string header = string.Create(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Type: {type}\r\nContent-Length: {data.Length}\r\n\r\n");
        await output.WriteAsync(Encoding.ASCII.GetBytes(header), token);
        await output.WriteAsync(data, token);
        await output.WriteAsync("\r\n"u8.ToArray(), token);
        await output.FlushAsync(token);
    }
}
