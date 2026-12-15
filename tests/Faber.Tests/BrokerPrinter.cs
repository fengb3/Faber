using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace Faber.Tests;

internal sealed class BrokerPrinter : IAsyncDisposable
{
    private readonly MqttServer server;
    private readonly MqttServerOptions options;
    private readonly X509Certificate2 certificate;
    private readonly string reportTopic;
    private readonly CancellationTokenSource stop = new();
    private TcpListener? relay;
    private Task forwarding = Task.CompletedTask;
    private int connectCount;
    private int requestCount;

    public X509Certificate2 Root { get; }
    public int Port => relay is null ? options.TlsEndpointOptions.Port : ((IPEndPoint)relay.LocalEndpoint).Port;
    public int ConnectCount => Volatile.Read(ref connectCount);
    public int RequestCount => Volatile.Read(ref requestCount);
    public bool ReceivedConnect => ConnectCount > 0;
    internal Channel<MqttApplicationMessage> JobRequests { get; } = Channel.CreateUnbounded<MqttApplicationMessage>();
    public TaskCompletionSource<string> Subscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<MqttApplicationMessage> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<MqttApplicationMessage> SecondRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<MqttApplicationMessage> ThirdRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private BrokerPrinter(string serial, string accessCode)
    {
        reportTopic = $"device/{serial}/report";
        Root = CreateRoot();
        certificate = IssuePrinterCertificate(serial, Root);
        options = new MqttServerOptionsBuilder()
            .WithoutDefaultEndpoint()
            .WithEncryptedEndpoint()
            .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
            .WithEncryptedEndpointBoundIPV6Address(IPAddress.None)
            .WithEncryptedEndpointPort(0)
            .WithEncryptionCertificate(certificate)
            .WithEncryptionSslProtocol(SslProtocols.Tls12)
            .Build();
        server = new MqttServerFactory().CreateMqttServer(options);
        server.ValidatingConnectionAsync += connection =>
        {
            Interlocked.Increment(ref connectCount);
            if (connection.ProtocolVersion != MqttProtocolVersion.V311)
                connection.ReasonCode = MqttConnectReasonCode.UnsupportedProtocolVersion;
            else if (connection.UserName != "bblp" || connection.Password != accessCode)
                connection.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };
        server.ClientSubscribedTopicAsync += subscription =>
        {
            Subscription.TrySetResult(subscription.TopicFilter.Topic);
            return Task.CompletedTask;
        };
        server.InterceptingPublishAsync += publish =>
        {
            if (publish.ApplicationMessage.Topic == $"device/{serial}/request")
            {
                var request = Interlocked.Increment(ref requestCount) switch
                {
                    1 => Request,
                    2 => SecondRequest,
                    3 => ThirdRequest,
                    _ => null,
                };
                request?.TrySetResult(publish.ApplicationMessage);
                JobRequests.Writer.TryWrite(publish.ApplicationMessage);
            }
            return Task.CompletedTask;
        };
    }

    public static Task<BrokerPrinter> StartAsync(string serial, string accessCode) =>
        StartAsync(serial, accessCode, interruptible: false);

    public static Task<BrokerPrinter> StartInterruptibleAsync(string serial, string accessCode) =>
        StartAsync(serial, accessCode, interruptible: true);

    private static async Task<BrokerPrinter> StartAsync(string serial, string accessCode, bool interruptible)
    {
        var printer = new BrokerPrinter(serial, accessCode);
        try
        {
            await printer.server.StartAsync();
            if (interruptible)
            {
                printer.relay = new TcpListener(IPAddress.Loopback, 0);
                printer.relay.Start();
                printer.forwarding = ForwardAsync(printer.relay, printer.options.TlsEndpointOptions.Port, printer.stop.Token);
            }
            return printer;
        }
        catch
        {
            await printer.DisposeAsync();
            throw;
        }
    }

    // MQTTnet can leave a graceful shutdown pending until keepalive. A single-client relay
    // lets disconnect tests reset the TLS transport after the last report has been processed.
    private static async Task ForwardAsync(TcpListener listener, int port, CancellationToken token)
    {
        using var reader = await listener.AcceptTcpClientAsync(token);
        using var broker = new TcpClient();
        await broker.ConnectAsync(IPAddress.Loopback, port, token);
        var readerStream = reader.GetStream();
        var brokerStream = broker.GetStream();
        try
        {
            await CompleteRelayAsync(
                readerStream.CopyToAsync(brokerStream, token), brokerStream.CopyToAsync(readerStream, token), token);
        }
        finally
        {
            reader.Client.LingerState = new LingerOption(true, 0);
            reader.Client.Close(0);
        }
    }

    internal static async Task CompleteRelayAsync(Task toBroker, Task toReader, CancellationToken token)
    {
        try
        {
            await Task.WhenAll(toBroker, toReader);
        }
        catch (IOException error) when (token.IsCancellationRequested &&
            (toBroker.IsCanceled || toReader.IsCanceled) &&
            error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // A closing camera client can reset one direction while teardown cancels
            // the opposite copy. WhenAll prioritizes that reset over cancellation.
        }
    }

    public async Task StopAsync()
    {
        await stop.CancelAsync();
        try
        {
            await forwarding;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The relay may be accepting a client or waiting for more traffic.
        }
        if (server.IsStarted)
            await server.StopAsync();
    }

    public Task ReportAsync(string payload, CancellationToken cancellationToken, bool retain = false, string? topic = null)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic(topic ?? reportTopic).WithPayload(payload).WithRetainFlag(retain).Build();
        return server.InjectApplicationMessage(new InjectedMqttApplicationMessage(message), cancellationToken);
    }

    public static X509Certificate2 CreateRoot()
    {
        using var key = RSA.Create(2048);
        // The MQTT and RTSP fixtures share a trust store. OpenSSL may select the first root with a matching subject.
        var request = new CertificateRequest($"CN=Faber test CA {Guid.NewGuid():N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    }

    internal static X509Certificate2 IssuePrinterCertificate(string serial, X509Certificate2 root)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={serial}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var leaf = request.Create(root, now.AddHours(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        using var signed = leaf.CopyWithPrivateKey(key);
        // Schannel needs a key container for a TLS server certificate. Disposing the imported key removes it.
        return X509CertificateLoader.LoadPkcs12(signed.Export(X509ContentType.Pkcs12), null);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            relay?.Dispose();
            stop.Dispose();
            server.Dispose();
            certificate.Dispose();
            Root.Dispose();
        }
    }
}
