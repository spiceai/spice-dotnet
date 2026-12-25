/*
Copyright 2026 The Spice.ai OSS Authors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SpiceTest;

/// <summary>
/// A minimal self-signed CA plus a server and a client leaf certificate, generated
/// fresh per test so no fixture files need to live in the repo. Shared by every test
/// that needs TLS with a private root or a client certificate.
/// </summary>
internal sealed class TestPki : IDisposable
{
    public X509Certificate2 CaCert { get; }
    public X509Certificate2 ServerCert { get; }

    /// <summary>A certificate from the same CA that names another host, not 127.0.0.1.</summary>
    public X509Certificate2 OtherHostServerCert { get; }
    public string ClientCertFile { get; }
    public string ClientKeyFile { get; }
    public string CaCertFile { get; }

    private readonly string _tempDir;
    // A single fixed validity window shared by the CA and every leaf certificate:
    // computing "now + 1 hour" separately for each cert let the leaf's notAfter land
    // a few milliseconds past the CA's, which CertificateRequest.Create rejects.
    private readonly DateTimeOffset _notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
    private readonly DateTimeOffset _notAfter = DateTimeOffset.UtcNow.AddHours(1);

    public TestPki()
    {
        _tempDir = Directory.CreateTempSubdirectory("spice-mtls-test-").FullName;

        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest(
            "CN=spice-dotnet-test-ca", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        CaCert = caRequest.CreateSelfSigned(_notBefore, _notAfter);

        ServerCert = MakeUsableAsServerCertificateOnWindows(IssueLeaf("CN=127.0.0.1", isServer: true));
        OtherHostServerCert = MakeUsableAsServerCertificateOnWindows(
            IssueLeaf("CN=other.example", isServer: true, dnsName: "other.example"));
        var (clientCertPem, clientKeyPem) = IssueLeafPem("CN=spice-dotnet-test-client");

        CaCertFile = Path.Combine(_tempDir, "ca.pem");
        File.WriteAllText(CaCertFile, CaCert.ExportCertificatePem());

        ClientCertFile = Path.Combine(_tempDir, "client-cert.pem");
        File.WriteAllText(ClientCertFile, clientCertPem);

        ClientKeyFile = Path.Combine(_tempDir, "client-key.pem");
        File.WriteAllText(ClientKeyFile, clientKeyPem);
    }

    private X509Certificate2 IssueLeaf(string subject, bool isServer, string? dnsName = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(isServer ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        if (isServer)
        {
            var sanBuilder = new SubjectAlternativeNameBuilder();
            if (dnsName == null)
            {
                sanBuilder.AddIpAddress(IPAddress.Loopback);
            }
            else
            {
                sanBuilder.AddDnsName(dnsName);
            }

            request.CertificateExtensions.Add(sanBuilder.Build());
        }

        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using var publicOnly = request.Create(CaCert, _notBefore, _notAfter, serial);
        return publicOnly.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// A cert whose private key is still the ephemeral CNG key CopyWithPrivateKey attached
    /// fails SslStream server-side use on Windows (Schannel needs the key in an importable
    /// PKCS#12 form; OpenSSL-backed macOS/Linux don't care) — round-trip through PKCS#12 so
    /// the certificate works as a server certificate on all three platforms this SDK targets.
    /// Only the server certificate needs this: it's the only one used live, in-process, as
    /// an SslStream certificate. The client certificate is only ever serialized to PEM files
    /// on disk (see IssueLeafPem) and reloaded independently later, so it never goes through
    /// SslStream directly in this process — and re-importing it here would be actively
    /// harmful, since exporting a PEM private key back out of a re-imported PKCS#12 CNG key
    /// fails on .NET 8 + Windows with "The requested operation is not supported."
    /// </summary>
    private static X509Certificate2 MakeUsableAsServerCertificateOnWindows(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows())
        {
            return certificate;
        }

        using (certificate)
        {
#pragma warning disable SYSLIB0057
            return new X509Certificate2(
                certificate.Export(X509ContentType.Pkcs12), (string?)null, X509KeyStorageFlags.Exportable);
#pragma warning restore SYSLIB0057
        }
    }

    private (string CertPem, string KeyPem) IssueLeafPem(string subject)
    {
        using var cert = IssueLeaf(subject, isServer: false);
        using var key = cert.GetRSAPrivateKey()!;
        return (cert.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    public void Dispose()
    {
        CaCert.Dispose();
        ServerCert.Dispose();
        OtherHostServerCert.Dispose();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; leaving a temp dir behind isn't worth failing the test.
        }
    }
}
