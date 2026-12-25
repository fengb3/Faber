using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Faber.Serve;

internal sealed class EventSocket(StateHub hub)
{
    private readonly Subscriber client = new();
    private const int MessageLimit = 16 * 1024;
    // An empty final fragment is legal even after exactly MessageLimit bytes.
    private readonly byte[] buffer = new byte[MessageLimit + 1];

    internal async Task RunAsync(HttpContext context, CancellationToken stopping)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted);
        try
        {
            client.Offer(new("ready"));
            var writer = WriteAsync(socket, lifetime.Token);
            var reader = ReadAsync(socket, lifetime.Token);
            await Task.WhenAny(reader, writer, client.Overflow.Task);
            await lifetime.CancelAsync();
            await Task.WhenAll(reader, writer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stopping);
        }
        finally
        {
            hub.Disconnect(client);
        }
    }

    private async Task ReadAsync(WebSocket socket, CancellationToken token)
    {
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested && !client.Overflow.Task.IsCompleted)
        {
            var command = await ReceiveAsync(socket, token);
            if (socket.State != WebSocketState.Open) break;
            hub.Apply(client, command);
        }
    }

    private async Task WriteAsync(WebSocket socket, CancellationToken token)
    {
        await foreach (var frame in client.Queue.Reader.ReadAllAsync(token))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame, EventJson.Default.Frame).AsMemory(),
                WebSocketMessageType.Text, true, timeout.Token);
        }
    }

    private async Task<Command?> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        int count = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(count), token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
            count += result.Count;
            if (count > MessageLimit) throw new InvalidDataException();
            if (result.EndOfMessage) break;
        }
        return Parse(buffer.AsMemory(0, count));
    }

    private static Command? Parse(ReadOnlyMemory<byte> jsonBytes)
    {
        string? requestId = null;
        try
        {
            using var json = JsonDocument.Parse(jsonBytes);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String)
            {
                try
                {
                    requestId = id.GetString();
                }
                catch (InvalidOperationException)
                {
                    // JsonDocument defers decoding escaped UTF-16 until GetString.
                    return null;
                }
            }
            // In particular, printerIds:null must not silently become a wildcard.
            if (root.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null))
                return new("", requestId ?? "");
            return root.Deserialize(EventJson.Default.Command);
        }
        catch (JsonException)
        {
            return requestId is null ? null : new("", requestId);
        }
    }
}
