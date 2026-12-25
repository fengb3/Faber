using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Faber.Tests;

[CollectionDefinition("Plugin source environment", DisableParallelization = true)]
public sealed class PluginSourceEnvironment;

[Collection("Plugin source environment")]
public sealed class PluginSourceTests
{
    private const string CatalogAddress = "https://plugins.example.invalid/releases/catalog.json";
    private static readonly string Rid = PluginSource.Rid;

    [Fact]
    public async Task ConfiguredSourceFetchesOnlySelectedPackageAndBadUpdateKeepsReceipt()
    {
        var home = Directory.CreateTempSubdirectory("faber-source-test-");
        string? previousHome = Environment.GetEnvironmentVariable("FABER_HOME");
        string? previousSource = Environment.GetEnvironmentVariable("FABER_PLUGIN_SOURCE");
        try
        {
            Environment.SetEnvironmentVariable("FABER_HOME", home.FullName);
            Environment.SetEnvironmentVariable("FABER_PLUGIN_SOURCE", null);
            await VerifyInstallAndUpdateAsync(home);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FABER_HOME", previousHome);
            Environment.SetEnvironmentVariable("FABER_PLUGIN_SOURCE", previousSource);
            home.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RedirectCatalogIsRejectedWithNoFollowupRequest()
    {
        using var origin = new ControlledOrigin(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://other.example.invalid/catalog.json");
            return response;
        });
        using var client = new HttpClient(origin);
        var result = await Assert.ThrowsAsync<PluginInstallException>(() => PluginSource.OpenAsync(CatalogAddress,
            CancellationToken.None, client));
        Assert.Equal("source_redirect", result.Code);
        Assert.Equal([CatalogAddress], origin.Requests);
    }

    [Fact]
    public async Task CatalogBodyLimitDoesNotRelyOnAdvertisedLength()
    {
        using var origin = new ControlledOrigin(_ =>
        {
            var body = new ByteArrayContent(new byte[1024 * 1024 + 1]);
            body.Headers.ContentLength = 1;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
        });
        using var client = new HttpClient(origin);
        var result = await Assert.ThrowsAsync<PluginInstallException>(() => PluginSource.OpenAsync(CatalogAddress,
            CancellationToken.None, client));
        Assert.Equal("invalid_source", result.Code);
    }

    [Fact]
    public async Task ProductionTransportRejectsUntrustedLoopbackCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = HandshakeAsync(listener, certificate, deadline.Token);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var result = await Assert.ThrowsAsync<PluginInstallException>(() =>
            PluginSource.OpenAsync($"https://127.0.0.1:{port}/catalog.json", deadline.Token));
        Assert.Equal("source_unavailable", result.Code);
        await server;
    }

    [Theory]
    [InlineData("http://plugins.example.invalid/catalog.json")]
    [InlineData("https://user@plugins.example.invalid/catalog.json")]
    [InlineData("https://plugins.example.invalid/a%2f..%2fcatalog.json")]
    [InlineData("https://plugins.example.invalid/catalog.json?token=demo")]
    [InlineData("catalog.json")]
    public void RejectsUntrustedLocationForms(string address) =>
        Assert.Equal("invalid_source", Assert.Throws<PluginInstallException>(() =>
            PluginLocation.Parse(address, requireAbsolute: true)).Code);

    private static async Task VerifyInstallAndUpdateAsync(DirectoryInfo home)
    {
        byte[] zip = CreatePackage();
        var first = Release("remote-sample", "1.0.0", Rid, "sample.zip", zip);
        var second = Release("remote-sample", "2.0.0", Rid, "updated.zip", zip);
        var foreign = Release(first.Id, "9.0.0", "different-rid", "foreign.zip", zip);
        var unrelated = Release("unrelated", "1.0.0", Rid, "unrelated.zip", zip);
        byte[] catalog = Catalog(first, foreign, unrelated);
        bool badPackage = true;
        using var origin = new ControlledOrigin(uri => uri.AbsolutePath switch
        {
            "/releases/catalog.json" => Reply(catalog),
            "/releases/sample.zip" => Reply(zip),
            "/releases/updated.zip" => Reply(badPackage ? [0] : zip),
            _ => throw new InvalidOperationException("Unexpected asset request")
        });
        using var client = new HttpClient(origin);
        var token = CancellationToken.None;
        var missing = await Assert.ThrowsAsync<PluginInstallException>(() => PluginSource.OpenAsync(null, token, client));
        Assert.Equal("source_required", missing.Code);
        Assert.Empty(origin.Requests);
        PluginSourceSettings.Save(CatalogAddress, Digest(catalog));
        var installed = await PluginStore.InstallAsync(first.Id, null, null, false, token, client);
        Assert.Equal("installed", Assert.Single(installed).State);
        Assert.Equal([CatalogAddress, "https://plugins.example.invalid/releases/sample.zip"], origin.Requests);
        Assert.Equal("unchanged", Assert.Single(await PluginStore.InstallAsync(first.Id, null, null, false, token, client)).State);
        Assert.Equal(3, origin.Requests.Count);

        var receipt = Path.Combine(home.FullName, "plugins", ".faber-managed-v1", "active", first.Id + ".json");
        byte[] old = await File.ReadAllBytesAsync(receipt, token);
        catalog = Catalog(first, second, foreign, unrelated);
        var pin = await Assert.ThrowsAsync<PluginInstallException>(() =>
            PluginStore.InstallAsync(first.Id, null, null, true, token, client));
        Assert.Equal("catalog_checksum_mismatch", pin.Code);
        Assert.Equal(4, origin.Requests.Count);
        PluginSourceSettings.Save(CatalogAddress, sha256: null);
        var bad = await Assert.ThrowsAsync<PluginInstallException>(() =>
            PluginStore.InstallAsync(first.Id, null, null, true, token, client));
        Assert.Equal("checksum_mismatch", bad.Code);
        Assert.Equal(old, await File.ReadAllBytesAsync(receipt, token));
        badPackage = false;
        Assert.Equal("updated", Assert.Single(await PluginStore.InstallAsync(first.Id, null, null, true, token, client)).State);
    }

    private static async Task HandshakeAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(peer.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            // Some TLS stacks finish the server handshake before the client checks trust.
            // Rejection must precede any HTTP request, even when the alert arrives on read.
            Assert.Equal(0, await tls.ReadAsync(new byte[1], token));
        }
        catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException or IOException)
        {
            // Either side can report the TLS alert first.
        }
    }

    private static byte[] CreatePackage()
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var manifest = new StreamWriter(archive.CreateEntry("example.supercli.json").Open());
            manifest.Write($$"""
                {"schemaVersion":2,"abiVersion":2,"id":"remote-fixture","rid":"{{Rid}}",
                 "library":"example.dll","catalogId":"{{new string('0', 64)}}","commands":[],"imports":[],"exports":[]}
                """);
            manifest.Close();
            // Copy a native runtime library header. Installation must never execute the synthetic plugin.
            string name = Rid switch
            {
                "win-x64" => "clrjit.dll",
                "osx-arm64" => "libclrjit.dylib",
                _ => "libclrjit.so"
            };
            using var native = File.OpenRead(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), name));
            using var library = archive.CreateEntry("example.dll").Open();
            byte[] header = new byte[4096];
            native.ReadExactly(header);
            library.Write(header);
        }

        return zip.ToArray();
    }

    private static byte[] Catalog(params PluginRelease[] releases) =>
        JsonSerializer.SerializeToUtf8Bytes(new PluginSourceCatalog(1, releases), PluginJson.Default.PluginSourceCatalog);

    private static PluginRelease Release(string id, string version, string rid, string file, byte[] bytes) =>
        new(id, version, rid, file, Digest(bytes), []);

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static HttpResponseMessage Reply(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class ControlledOrigin(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            Requests.Add(uri.AbsoluteUri);
            return Task.FromResult(respond(uri));
        }
    }
}
