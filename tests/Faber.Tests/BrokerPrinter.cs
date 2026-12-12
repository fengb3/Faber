using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    private int connectCount;
    private int requestCount;

    public X509Certificate2 Root { get; }
    public int Port => options.TlsEndpointOptions.Port;
    public int ConnectCount => Volatile.Read(ref connectCount);
    public int RequestCount => Volatile.Read(ref requestCount);
    public bool ReceivedConnect => ConnectCount > 0;
    public TaskCompletionSource<string> Subscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<MqttApplicationMessage> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
                Interlocked.Increment(ref requestCount);
                Request.TrySetResult(publish.ApplicationMessage);
            }
            return Task.CompletedTask;
        };
    }

    public static async Task<BrokerPrinter> StartAsync(string serial, string accessCode)
    {
        var printer = new BrokerPrinter(serial, accessCode);
        try
        {
            await printer.server.StartAsync();
            return printer;
        }
        catch
        {
            await printer.DisposeAsync();
            throw;
        }
    }

    public Task StopAsync() => server.StopAsync();

    public Task ReportAsync(string payload, CancellationToken cancellationToken, bool retain = false, string? topic = null)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic(topic ?? reportTopic).WithPayload(payload).WithRetainFlag(retain).Build();
        return server.InjectApplicationMessage(new InjectedMqttApplicationMessage(message), cancellationToken);
    }

    public static X509Certificate2 CreateRoot()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Faber test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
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
        if (server.IsStarted)
            await server.StopAsync();
        server.Dispose();
        certificate.Dispose();
        Root.Dispose();
    }
}
