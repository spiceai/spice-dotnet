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

using Spice;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// The builder rejects a certificate path that names no file: null, empty, or whitespace. A
/// client built from one would verify the server against the system trust store, or send no
/// client certificate, without the caller having asked for either.
/// </summary>
[TestFixture]
public class TlsCertificatePathTest
{
    private static readonly string[] NoPath = { "", " ", "\t" };

    [Test]
    public void ANullRootCertificatePath_IsRejected()
    {
        var thrown = Assert.Throws<ArgumentNullException>(() => new SpiceClientBuilder().WithTlsRootCertificate(null!));

        Assert.That(thrown!.ParamName, Is.EqualTo("caFile"));
    }

    [TestCaseSource(nameof(NoPath))]
    public void ARootCertificatePathThatIsEmpty_IsRejected(string path)
    {
        var thrown = Assert.Throws<ArgumentException>(() => new SpiceClientBuilder().WithTlsRootCertificate(path));

        Assert.That(thrown!.ParamName, Is.EqualTo("caFile"));
    }

    [TestCase(true, false, "certFile")]
    [TestCase(false, true, "keyFile")]
    [TestCase(true, true, "certFile")]
    public void ANullClientCertificateOrKeyPath_IsRejected(bool nullCert, bool nullKey, string expectedParameter)
    {
        using var pki = new TestPki();

        var thrown = Assert.Throws<ArgumentNullException>(() => new SpiceClientBuilder()
            .WithTlsClientCertificate(nullCert ? null! : pki.ClientCertFile, nullKey ? null! : pki.ClientKeyFile));

        Assert.That(thrown!.ParamName, Is.EqualTo(expectedParameter));
    }

    [TestCaseSource(nameof(NoPath))]
    public void AClientCertificateOrKeyPathThatIsEmpty_IsRejected(string path)
    {
        using var pki = new TestPki();

        var cert = Assert.Throws<ArgumentException>(() => new SpiceClientBuilder().WithTlsClientCertificate(path, pki.ClientKeyFile));
        var key = Assert.Throws<ArgumentException>(() => new SpiceClientBuilder().WithTlsClientCertificate(pki.ClientCertFile, path));

        Assert.Multiple(() =>
        {
            Assert.That(cert!.ParamName, Is.EqualTo("certFile"));
            Assert.That(key!.ParamName, Is.EqualTo("keyFile"));
        });
    }

    // A call that is rejected changes nothing: the builder does not start asking for TLS.
    [Test]
    public async Task ARejectedPath_LeavesTheBuilderAsItWas()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var flight = await StartServerAsync(state);
        var builder = new SpiceClientBuilder().WithFlightAddress(FlightAddress(flight)).WithMaxRetries(0);

        Assert.Multiple(() =>
        {
            Assert.That(() => builder.WithTlsRootCertificate(null!), Throws.ArgumentNullException);
            Assert.That(() => builder.WithTlsClientCertificate(null!, null!), Throws.ArgumentNullException);
        });

        using var client = builder.Build();
        using var reader = await client.SqlAsync("SELECT 1");
        Assert.That(state.Calls.Count(call => call.Rpc == DoGetRpc), Is.EqualTo(1));
    }
}
