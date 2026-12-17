using System.IO.Pipes;
using System.Text.Json;
using Faber.Credentials;
using Faber.Registry;

namespace Faber.Serve;

internal sealed record ServiceInfo(bool Running, string? Host = null, int? Port = null, int? Pid = null);
internal sealed record ControlMessage(string Command, string? Argument = null);

internal sealed class ServiceControl
{
    internal static readonly string Stopped = JsonSerializer.Serialize(new ServiceInfo(false), ServiceJson.Default.ServiceInfo);
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly string lockFile;
    private readonly string endpoint;

    internal ServiceControl()
    {
        DirectoryPath = Path.Combine(Path.GetFullPath(PrinterRegistry.Home), "serve");
        Directory.CreateDirectory(DirectoryPath);
        lockFile = Path.Combine(DirectoryPath, "service.lock");
        endpoint = Path.Combine(DirectoryPath, "instance");
    }

    internal string DirectoryPath { get; }

    // Keep the inode even after shutdown. A crash releases the lease, making a stale endpoint harmless.
    internal FileStream? TryAcquire()
    {
        try
        {
            return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return null;
        }
    }

    internal bool Idle()
    {
        using var lease = TryAcquire();
        return lease is not null;
    }

    internal Guid? Instance()
    {
        try
        {
            using var file = new FileStream(endpoint, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> buffer = stackalloc byte[16];
            file.ReadExactly(buffer);
            return new Guid(buffer);
        }
        catch (IOException ex) when (ex is FileNotFoundException or EndOfStreamException)
        {
            return null;
        }
    }

    private void Publish(Guid id)
    {
        string temp = $"{endpoint}.{id:N}.tmp";
        try
        {
            using (var file = PrinterCredentialStore.CreatePrivateFile(temp))
                file.Write(id.ToByteArray());
            File.Move(temp, endpoint, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal async Task<string> SendAsync(ControlMessage message, CancellationToken token)
    {
        if (Idle())
        {
            if (message.Command is "status" or "stop" or "restart") return Stopped;
            throw new InvalidOperationException("服务尚未运行，请先启动 faber serve。");
        }
        Guid id = Instance() ?? throw new IOException("服务正在启动，请稍后重试。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", $"faber-{id:N}", PipeDirection.InOut, Options);
        await pipe.ConnectAsync(deadline.Token);
        using var reader = new StreamReader(pipe);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        string request = JsonSerializer.Serialize(message, ServiceJson.Default.ControlMessage);
        await writer.WriteLineAsync(request.AsMemory(), deadline.Token);
        string? response = await reader.ReadLineAsync(deadline.Token);
        await writer.WriteLineAsync("ok".AsMemory(), deadline.Token);
        if (string.IsNullOrEmpty(response)) throw new InvalidOperationException("本机管理命令失败，请检查客户端名称、授权 ID 和文件权限。");
        if (message.Command is "stop" or "restart")
        {
            while (!Idle() && !Replaced(id))
                await Task.Delay(50, deadline.Token);
        }
        return response;
    }

    private bool Replaced(Guid id)
    {
        try
        {
            return Instance() is Guid current && current != id;
        }
        catch (UnauthorizedAccessException ex) when (OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x80070005))
        {
            // After the acknowledgement, a delete-pending endpoint may deny opens.
            // Only lease release or a different instance can confirm shutdown.
            return false;
        }
    }

    internal async Task ListenAsync(Guid id, ServiceInfo info, ClientGrants grants, CancellationToken token)
    {
        using var pipe = new NamedPipeServerStream($"faber-{id:N}", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, Options);
        Publish(id);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(token);
                try
                {
                    if (await HandleAsync(pipe, info, grants, token)) return;
                }
                catch (Exception ex) when (ex is IOException or JsonException or ArgumentException
                    or UnauthorizedAccessException or OperationCanceledException)
                {
                    // A lost CLI connection or bad local request must not terminate the service.
                }
                finally
                {
                    pipe.Disconnect();
                }
            }
        }
        finally
        {
            File.Delete(endpoint);
        }
    }

    private static async Task<bool> HandleAsync(NamedPipeServerStream pipe, ServiceInfo info, ClientGrants grants,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var line = await reader.ReadLineAsync(limit.Token) ?? throw new IOException();
        var request = JsonSerializer.Deserialize(line, ServiceJson.Default.ControlMessage) ?? throw new JsonException();
        var response = request.Command switch
        {
            "status" or "restart" => JsonSerializer.Serialize(info, ServiceJson.Default.ServiceInfo),
            "stop" => Stopped,
            "pair" => JsonSerializer.Serialize(grants.Issue(request.Argument ?? ""), ServiceJson.Default.Pairing),
            "clients" => JsonSerializer.Serialize(grants.Clients(), ServiceJson.Default.ClientInfoArray),
            "revoke" when Guid.TryParse(request.Argument, out var id) && grants.Revoke(id) => "{\"revoked\":true}",
            _ => ""
        };
        await writer.WriteLineAsync(response.AsMemory(), limit.Token);
        // Wait for the client to read the response before Disconnect discards pending Windows writes.
        await reader.ReadLineAsync(limit.Token);
        return request.Command is "stop" or "restart";
    }
}
