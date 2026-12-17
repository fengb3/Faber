using System.IO.Pipes;
using Faber.Serve;

namespace Faber.Tests;

[Collection("Access code environment")]
public sealed class ServiceControlTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-stop-");

    [Theory]
    [InlineData("stop")]
    [InlineData("restart")]
    public async Task Acknowledged_shutdown_still_requires_lease_release_when_endpoint_becomes_inaccessible(string command)
    {
        if (!OperatingSystem.IsWindows()) return;
        var previous = Environment.GetEnvironmentVariable("FABER_HOME");
        ServiceControl control;
        try
        {
            Environment.SetEnvironmentVariable("FABER_HOME", home.FullName);
            control = new ServiceControl();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FABER_HOME", previous);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var lease = control.TryAcquire();
        Assert.NotNull(lease);
        Guid id = Guid.NewGuid();
        string endpoint = Path.Combine(control.DirectoryPath, "instance");
        await File.WriteAllBytesAsync(endpoint, id.ToByteArray(), token);
        using var server = new NamedPipeServerStream($"faber-{id:N}", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var stopping = control.SendAsync(new(command), token);
        await server.WaitForConnectionAsync(token);
        using var reader = new StreamReader(server, leaveOpen: true);
        using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
        Assert.Contains(command, await reader.ReadLineAsync(token), StringComparison.Ordinal);
        // Hold ERROR_ACCESS_DENIED deterministically, as for a Windows delete-pending file.
        File.Delete(endpoint);
        Directory.CreateDirectory(endpoint);
        await writer.WriteLineAsync("response".AsMemory(), token);
        Assert.Equal("ok", await reader.ReadLineAsync(token));
        await Task.WhenAny(stopping, Task.Delay(150, token));
        Assert.False(stopping.IsCompletedSuccessfully);
        await lease.DisposeAsync();
        Assert.Equal("response", await stopping);
    }

    public void Dispose() => home.Delete(recursive: true);
}
