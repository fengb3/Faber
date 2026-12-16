using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Faber.Sdk;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;

namespace Faber.Drivers.Bambu;

internal sealed class MqttRequestException(ProbeFailure failure, string message) : IOException(message)
{
    internal ProbeFailure Failure { get; } = failure;
}

internal static class BambuLanReader
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);
    private static readonly Lazy<X509Certificate2Collection> PrinterRoots = new(LoadPrinterRoots);

    internal static X509Certificate2Collection TrustedRoots => PrinterRoots.Value;

    internal static MqttClientOptions CreateOptions(
        string host, string deviceId, string accessCode, int port, X509Certificate2Collection trustedRoots,
        X509Certificate2Collection? intermediates = null)
    {
        if (trustedRoots.Count == 0)
            throw new IOException("缺少拓竹打印机根证书。");

        return new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithTlsOptions(tls => tls.UseTls()
                .WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13)
                .WithTargetHost(deviceId)
                .WithTrustChain(trustedRoots)
                .WithRevocationMode(X509RevocationMode.NoCheck)
                .WithCertificateValidationHandler(certificate => ValidatePrinterCertificate(deviceId, certificate.Certificate,
                    certificate.Chain, certificate.SslPolicyErrors, intermediates)))
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithClientId($"faber-{Guid.NewGuid():N}"[..22])
            .WithCredentials("bblp", accessCode)
            .WithCleanSession()
            .Build();
    }

    internal static bool ValidatePrinterCertificate(string deviceId, X509Certificate? certificate, X509Chain? chain,
        SslPolicyErrors errors, X509Certificate2Collection? intermediates, Action? incomplete = null)
    {
        if (certificate is not X509Certificate2 leaf || !leaf.MatchesHostname(deviceId, allowWildcards: false, allowCommonName: true))
            return false;
        if (errors == SslPolicyErrors.RemoteCertificateChainErrors && chain?.ChainStatus is [{ Status: X509ChainStatusFlags.PartialChain }])
            incomplete?.Invoke();
        if (errors != SslPolicyErrors.None) return false;
        // Keep only intermediate issuers from a verified connection, never a new trust anchor.
        if (intermediates is not null && chain is not null)
        {
            for (int i = 1; i < chain.ChainElements.Count - 1; i++)
                intermediates.Add(X509CertificateLoader.LoadCertificate(chain.ChainElements[i].Certificate.RawData));
        }
        return true;
    }

    internal static bool IsReport(MqttApplicationMessage message, string deviceId) =>
        !message.Retain && message.Topic == $"device/{deviceId}/report";

    internal static Task<PrinterObservation> ReadObservationAsync(
        string host, string deviceId, string accessCode, string[]? sections, CancellationToken cancellationToken) =>
        ReadObservationAsync(host, deviceId, accessCode, 8883, TrustedRoots, sections, cancellationToken);

    // An injected client retains the read handlers. Use it for one read and dispose it in the caller.
    internal static Task<PrinterObservation> ReadObservationAsync(
        string host, string deviceId, string accessCode, int port, X509Certificate2Collection trustedRoots,
        string[]? sections, CancellationToken cancellationToken, TimeSpan? timeout = null, IMqttClient? mqttClient = null) =>
        ReadAsync(host, deviceId, accessCode, port, trustedRoots, timeout,
            sections ?? ["status"], reports => sections is null ? reports.ObserveProbe() : reports.Observe(sections),
            cancellationToken, mqttClient);

    internal static Task<PrinterSnapshot> ReadAsync(
        string host, string deviceId, string accessCode, int port, X509Certificate2Collection trustedRoots,
        CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        ReadAsync(host, deviceId, accessCode, port, trustedRoots, timeout,
            ["status"], reports => reports.Latest!, cancellationToken);

    [SuppressMessage("Usage", "MA0054", Justification = "Keep broker-provided text and connection details out of user-visible MQTT exceptions.")]
    private static async Task<T> ReadAsync<T>(
        string host, string deviceId, string accessCode, int port, X509Certificate2Collection trustedRoots,
        TimeSpan? timeout, string[] sections, Func<BambuReports, T> project, CancellationToken cancellationToken,
        IMqttClient? mqttClient = null) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? ReadTimeout);
        using var ownedClient = mqttClient is null ? new MqttClientFactory().CreateMqttClient() : null;
        var client = mqttClient ?? ownedClient!;
        var options = CreateOptions(host, deviceId, accessCode, port, trustedRoots);

        try
        {
            return await ReadReportsAsync(client, options, deviceId, sections, project, deadline.Token, cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is not MqttRequestException)
        {
            throw new TimeoutException("等待打印机状态超时。请核对设备地址、序列号和网络连接。");
        }
    }

    private static async Task<T> ReadReportsAsync<T>(
        IMqttClient client, MqttClientOptions options, string deviceId, string[] sections, Func<BambuReports, T> project,
        CancellationToken deadline, CancellationToken cancellationToken) where T : class
    {
        long started = Stopwatch.GetTimestamp();
        bool requireStatus = sections.Contains("status", StringComparer.Ordinal);
        var invalid = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? signalInvalid = requireStatus ? () => invalid.TrySetResult() : null;
        bool allowCameraOnly = sections.All(section => section == "cameras");
        var reports = new BambuReports(deviceId) { IncludeJob = requireStatus };
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        T? latest = null;
        bool hasState = false;
        client.ApplicationMessageReceivedAsync += message =>
        {
            if (!IsReport(message.ApplicationMessage, deviceId))
                return Task.CompletedTask;

            long previousFull = reports.FullRevision;
            if (!reports.Merge(message.ApplicationMessage.Payload, DateTimeOffset.UtcNow, allowCameraOnly, invalidStatus: signalInvalid)
                || reports.Latest is not { } snapshot)
                return Task.CompletedTask;

            if (requireStatus && !UsableStatus(snapshot, hasState))
                return Task.CompletedTask;

            // Store an immutable result. A later, incomplete pushall can replace
            // the parser baseline while the first usable result is awaiting delivery.
            try
            {
                Volatile.Write(ref latest, project(reports));
                hasState = snapshot.State is not null;
                received.TrySetResult();
                if (CompletesBaseline(reports, requireStatus, previousFull))
                    fullReport.TrySetResult();
            }
            catch (Exception ex)
            {
                received.TrySetException(ex);
                fullReport.TrySetException(ex);
            }
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += _ =>
        {
            received.TrySetResult();
            fullReport.TrySetResult();
            return Task.CompletedTask;
        };

        if (await TryRequestReportAsync(client, options, deviceId, deadline) is { } failure)
            throw failure;
        await WaitForReportAsync(received.Task, invalid.Task, started, deadline, cancellationToken);
        if (Volatile.Read(ref latest) is null)
            throw new IOException("读取状态时打印机断开了连接。");

        await WaitForFullReportAsync(fullReport.Task, deadline, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Volatile.Read(ref latest)!;
    }

    // A partial result can improve on another partial result, but cannot replace a known state.
    private static bool UsableStatus(PrinterSnapshot snapshot, bool hasState) =>
        snapshot.State is not null || (!hasState && BambuReports.HasPartialStatus(snapshot));

    // An earlier unusable pushall must not make a later status delta finish the wait.
    private static bool CompletesBaseline(BambuReports reports, bool requireStatus, long previousFull) =>
        requireStatus ? reports.FullRevision != previousFull : reports.HasFullReport;

    private static async Task WaitForReportAsync(Task received, Task invalid, long started,
        CancellationToken deadline, CancellationToken cancellationToken)
    {
        // Silence uses the full transport timeout. After malformed data, leave room for a
        // valid replacement but classify the round before the service cancels it at 19 s.
        if (await Task.WhenAny(received, invalid).WaitAsync(deadline) == received)
        {
            await received;
            return;
        }

        var remaining = TimeSpan.FromSeconds(14) - Stopwatch.GetElapsedTime(started);
        try
        {
            await received.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, deadline);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MqttRequestException(ProbeFailure.Protocol, "打印机没有返回有效的状态报告。");
        }
    }

    internal static async Task RequestReportAsync(
        IMqttClient client, MqttClientOptions options, string deviceId, CancellationToken cancellationToken)
    {
        if (await TryRequestReportAsync(client, options, deviceId, cancellationToken) is { } error)
            throw new IOException(error.Message);
    }

    // Only return local diagnostics. Callers must never print MQTT or TLS exception text.
    internal static async Task<MqttRequestException?> TryRequestReportAsync(
        IMqttClient client, MqttClientOptions options, string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            return await ConnectAndRequestAsync(client, options, deviceId, cancellationToken);
        }
        catch (Exception ex) when (ex.GetBaseException() is AuthenticationException || ex is AuthenticationException)
        {
            return new(ProbeFailure.Certificate, "打印机 TLS 证书验证失败。请核对设备序列号、证书和系统时间。");
        }
        catch (MqttProtocolViolationException)
        {
            return new(ProbeFailure.Protocol, "打印机 MQTT 响应无效。");
        }
        catch (Exception ex) when (ex is MqttCommunicationException or SocketException)
        {
            return new(ProbeFailure.Transport, "无法通过局域网读取打印机状态。请检查设备地址与 MQTT 连接。");
        }
    }

    private static async Task<MqttRequestException?> ConnectAndRequestAsync(
        IMqttClient client, MqttClientOptions options, string deviceId, CancellationToken cancellationToken)
    {
        var connection = await client.ConnectAsync(options, cancellationToken);
        if (connection.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized)
            return new(ProbeFailure.Authentication, "打印机拒绝登录。请核对机身显示的局域网访问码。");
        if (connection.ResultCode != MqttClientConnectResultCode.Success)
            return new(ProbeFailure.Transport, "打印机拒绝了 MQTT 连接。请检查设备的局域网设置。");

        var subscription = new MqttClientSubscribeOptionsBuilder().WithTopicFilter($"device/{deviceId}/report").Build();
        var acknowledgement = await client.SubscribeAsync(subscription, cancellationToken);
        if (acknowledgement.Items.Count != 1 || acknowledgement.Items.First().ResultCode != MqttClientSubscribeResultCode.GrantedQoS0)
            return new(ProbeFailure.Permission, "打印机拒绝了状态订阅。请核对设备序列号与局域网权限。");

        await RequestFullReportAsync(client, deviceId, cancellationToken);
        return null;
    }

    internal static async Task RequestFullReportAsync(IMqttClient client, string deviceId, CancellationToken cancellationToken)
    {
        var request = new MqttApplicationMessageBuilder()
            .WithTopic($"device/{deviceId}/request")
            .WithPayload("""{"pushing":{"sequence_id":"0","command":"pushall"}}""")
            .Build();
        await client.PublishAsync(request, cancellationToken);
    }

    private static async Task WaitForFullReportAsync(Task fullReport, CancellationToken deadline, CancellationToken cancellationToken)
    {
        // A routine delta can beat the pushall reply. Give the printer time to supply
        // its full baseline, returning merged live fields if it only sends deltas.
        using var waitForFull = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        waitForFull.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await fullReport.WaitAsync(waitForFull.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A live state is already available when this shorter wait expires.
        }
    }

    private static X509Certificate2Collection LoadPrinterRoots()
    {
        // Bambu Studio resources/cert/printer.cer includes roots and cross-signed copies.
        using var stream = typeof(BambuLanReader).Assembly.GetManifestResourceStream("Faber.Drivers.Bambu.printer.cer")
            ?? throw new IOException("缺少拓竹打印机根证书。");
        using var reader = new StreamReader(stream);
        var bundle = new X509Certificate2Collection();
        bundle.ImportFromPem(reader.ReadToEnd());
        var roots = new X509Certificate2Collection();
        foreach (var certificate in bundle)
        {
            if (certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
                roots.Add(certificate);
            else
                certificate.Dispose();
        }
        return roots;
    }
}
