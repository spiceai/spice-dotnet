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
using Spice.Nsql;
using Spice.Search;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// A client that asks for TLS must not connect without it. Asking for TLS means
/// <c>WithTls()</c>, <c>WithTlsRootCertificate</c> or <c>WithTlsClientCertificate</c>; an address
/// passed to <c>WithFlightAddress</c> or <c>WithHttpAddress</c> that names a scheme without TLS
/// contradicts that, and <c>Build()</c> refuses the pair instead of connecting in plaintext. An
/// address that was not set stays at its local default, which has no TLS: the calls that would
/// use it are refused.
/// </summary>
[TestFixture]
public class TlsAddressConsistencyTest
{
    private static readonly string[] TlsSettings = { "WithTls", "WithTlsRootCertificate", "WithTlsClientCertificate" };

    private static SpiceClientBuilder Apply(SpiceClientBuilder builder, string setting, TestPki pki) => setting switch
    {
        "WithTls" => builder.WithTls(),
        "WithTlsRootCertificate" => builder.WithTlsRootCertificate(pki.CaCertFile),
        _ => builder.WithTlsClientCertificate(pki.ClientCertFile, pki.ClientKeyFile),
    };

    [TestCaseSource(nameof(TlsSettings))]
    public async Task TlsAskedFor_WithAPlaintextFlightAddress_IsRefusedAtBuild(string setting)
    {
        using var pki = new TestPki();
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        var address = FlightAddress(app);

        // Either order: the setting before the address, and after it.
        var settingFirst = Apply(new SpiceClientBuilder(), setting, pki).WithFlightAddress(address);
        var addressFirst = Apply(new SpiceClientBuilder().WithFlightAddress(address), setting, pki);

        foreach (var builder in new[] { settingFirst, addressFirst })
        {
            var thrown = Assert.Throws<InvalidOperationException>(() =>
            {
                using var client = builder.Build();
                // Without the refusal the query below runs, over a connection without TLS.
                client.SqlAsync("SELECT 1").GetAwaiter().GetResult().Dispose();
            });

            Assert.Multiple(() =>
            {
                Assert.That(thrown!.Message, Does.Contain(address));
                Assert.That(thrown.Message, Does.Contain("TLS"));
            });
        }

        Assert.That(state.Calls, Is.Empty, "nothing may be sent without TLS");
    }

    [TestCaseSource(nameof(TlsSettings))]
    public void TlsAskedFor_WithAPlaintextFlightAddress_IsRefusedAtBuild_WithAnApiKeyToo(string setting)
    {
        using var pki = new TestPki();
        var builder = Apply(new SpiceClientBuilder().WithFlightAddress("grpc://127.0.0.1:50051"), setting, pki)
            .WithApiKey("plain-key");

        var thrown = Assert.Throws<InvalidOperationException>(() => builder.Build().Dispose());

        Assert.That(thrown!.Message, Does.Contain("grpc://127.0.0.1:50051"));
    }

    [TestCaseSource(nameof(TlsSettings))]
    public void TlsAskedFor_WithAPlaintextHttpAddress_IsRefusedAtBuild(string setting)
    {
        using var pki = new TestPki();
        var builder = Apply(
            new SpiceClientBuilder()
                .WithFlightAddress("grpc+tls://127.0.0.1:50051")
                .WithHttpAddress("http://127.0.0.1:8090"),
            setting,
            pki);

        var thrown = Assert.Throws<InvalidOperationException>(() => builder.Build().Dispose());

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.Contain("http://127.0.0.1:8090"));
            Assert.That(thrown.Message, Does.Contain("TLS"));
        });
    }

    [TestCaseSource(nameof(TlsSettings))]
    public void TlsAskedFor_WithTlsAddresses_Builds(string setting)
    {
        using var pki = new TestPki();
        var builder = Apply(
            new SpiceClientBuilder()
                .WithFlightAddress("grpc+tls://127.0.0.1:50051")
                .WithHttpAddress("https://127.0.0.1:8090"),
            setting,
            pki);

        Assert.DoesNotThrow(() => builder.Build().Dispose());
    }

    // An address without a scheme takes its scheme from the TLS setting, so there is nothing to contradict.
    [Test]
    public void TlsAskedFor_WithAFlightAddressWithoutAScheme_Builds()
    {
        Assert.DoesNotThrow(() => new SpiceClientBuilder().WithFlightAddress("127.0.0.1:50051").WithTls().Build().Dispose());
    }

    // An address the caller did not set stays at the SDK's local default, which has no TLS.
    // A client that asks for TLS and uses only the other address is built; a call that would
    // go to the default address is refused, instead of going out without TLS.
    [TestCaseSource(nameof(TlsSettings))]
    public void TlsAskedFor_WithTheDefaultFlightAddress_RefusesFlightCalls(string setting)
    {
        using var pki = new TestPki();
        using var client = Apply(new SpiceClientBuilder().WithHttpAddress("https://127.0.0.1:8090"), setting, pki).Build();

        var calls = new (string Name, Func<Task> Call)[]
        {
            ("SqlAsync", () => client.SqlAsync("SELECT 1")),
            ("SqlWithParamsAsync", () => client.SqlWithParamsAsync("SELECT $1", 1L)),
            ("QueryAsync", () => client.QueryAsync("SELECT 1")),
            ("QueryWithParamsAsync", () => client.QueryWithParamsAsync("SELECT $1", 1L)),
        };

        foreach (var (name, call) in calls)
        {
            var thrown = Assert.ThrowsAsync<InvalidOperationException>(async () => await call(), name);
            Assert.That(thrown!.Message, Does.Contain("WithFlightAddress").And.Contain("TLS"), name);
        }
    }

    [TestCaseSource(nameof(TlsSettings))]
    public void TlsAskedFor_WithTheDefaultHttpAddress_RefusesHttpCalls(string setting)
    {
        using var pki = new TestPki();
        using var client = Apply(new SpiceClientBuilder().WithFlightAddress("grpc+tls://127.0.0.1:50051"), setting, pki).Build();

        var calls = new (string Name, Func<Task> Call)[]
        {
            ("RefreshDatasetAsync", () => client.RefreshDatasetAsync("orders")),
            ("IsSpiceHealthyAsync", () => client.IsSpiceHealthyAsync()),
            ("IsSpiceReadyAsync", () => client.IsSpiceReadyAsync()),
            ("GetRuntimeStatusAsync", () => client.GetRuntimeStatusAsync()),
            ("SearchAsync", () => client.SearchAsync(new SearchRequest("x"))),
            ("ListActiveQueriesAsync", () => client.ListActiveQueriesAsync()),
            ("CancelActiveQueryAsync", () => client.CancelActiveQueryAsync("id")),
            ("NsqlAsync", () => client.NsqlAsync(new NsqlRequest("x"))),
            ("NsqlGenerateSqlAsync", () => client.NsqlGenerateSqlAsync(new NsqlRequest("x"))),
        };

        foreach (var (name, call) in calls)
        {
            var thrown = Assert.ThrowsAsync<InvalidOperationException>(async () => await call(), name);
            Assert.That(thrown!.Message, Does.Contain("WithHttpAddress").And.Contain("TLS"), name);
        }
    }

    // With neither address set the client is built too, and every call is refused.
    [TestCaseSource(nameof(TlsSettings))]
    public void TlsAskedFor_WithNoAddressSet_RefusesEveryCall(string setting)
    {
        using var pki = new TestPki();
        using var client = Apply(new SpiceClientBuilder(), setting, pki).Build();

        var flight = Assert.ThrowsAsync<InvalidOperationException>(async () => await client.SqlAsync("SELECT 1"));
        var http = Assert.ThrowsAsync<InvalidOperationException>(async () => await client.IsSpiceReadyAsync());

        Assert.Multiple(() =>
        {
            Assert.That(flight!.Message, Does.Contain("WithFlightAddress"));
            Assert.That(http!.Message, Does.Contain("WithHttpAddress"));
        });
    }

    // A certificate file that cannot be read fails at Build(), also when the calls that would
    // have used it are refused.
    [Test]
    public void TlsAskedFor_WithNoAddressSet_StillReadsTheCertificateFiles()
    {
        var thrown = Assert.Catch(() => new SpiceClientBuilder().WithTlsRootCertificate("/nonexistent/ca.pem").Build().Dispose());

        Assert.That(thrown, Is.Not.InstanceOf<InvalidOperationException>());
    }

    // With an API key, gRPC refuses to create a channel that has credentials and no TLS. A
    // client that only makes HTTP calls must not fail to build over the Flight default.
    [Test]
    public void TlsAskedFor_WithAnApiKey_AnHttpOnlyClientBuilds()
    {
        using var pki = new TestPki();

        Assert.DoesNotThrow(() => new SpiceClientBuilder()
            .WithHttpAddress("https://127.0.0.1:8090")
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithApiKey("plain-key")
            .Build()
            .Dispose());
    }

    [Test]
    public void TlsAskedFor_WithOnlyOneAddressSet_Builds()
    {
        using var pki = new TestPki();

        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => new SpiceClientBuilder()
                .WithHttpAddress("https://127.0.0.1:8090")
                .WithTlsRootCertificate(pki.CaCertFile)
                .Build()
                .Dispose());
            Assert.DoesNotThrow(() => new SpiceClientBuilder()
                .WithFlightAddress("grpc+tls://127.0.0.1:50051")
                .WithTlsRootCertificate(pki.CaCertFile)
                .Build()
                .Dispose());
        });
    }

    // System.Uri reads a backslash in an http address as a slash, so these are addresses
    // without TLS that do not start with "http://". Only an https address has TLS.
    [TestCase("http:\\\\127.0.0.1:8090")]
    [TestCase("http:\\/127.0.0.1:8090")]
    [TestCase("HTTP:\\\\127.0.0.1:8090")]
    [TestCase("http:/127.0.0.1:8090")]
    [TestCase("http:127.0.0.1:8090")]
    [TestCase("ftp://127.0.0.1:8090")]
    [TestCase("127.0.0.1:8090")]
    public void TlsAskedFor_WithAnHttpAddressThatIsNotHttps_IsRefusedAtBuild(string address)
    {
        var builder = new SpiceClientBuilder()
            .WithFlightAddress("grpc+tls://127.0.0.1:50051")
            .WithHttpAddress(address)
            .WithTls();

        var thrown = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.That(thrown!.Message, Does.Contain("HTTP address").And.Contain(address));
    }

    [TestCase("https://127.0.0.1:8090")]
    [TestCase("HTTPS://127.0.0.1:8090")]
    [TestCase("https:\\\\127.0.0.1:8090")]
    public void TlsAskedFor_WithAnHttpsAddress_Builds(string address)
    {
        Assert.DoesNotThrow(() => new SpiceClientBuilder()
            .WithFlightAddress("grpc+tls://127.0.0.1:50051")
            .WithHttpAddress(address)
            .WithTls()
            .Build()
            .Dispose());
    }

    // Build() configures the one client a builder holds. A second Build(), after TLS is asked
    // for, must leave nothing from the first that a call could still use.
    [TestCaseSource(nameof(TlsSettings))]
    public void ABuilderBuiltAgainWithTlsAskedFor_KeepsNoTransportFromTheFirstBuild(string setting)
    {
        using var pki = new TestPki();
        var builder = new SpiceClientBuilder().WithMaxRetries(0);
        using var first = builder.Build();

        using var second = Apply(builder, setting, pki).Build();

        var flight = Assert.ThrowsAsync<InvalidOperationException>(async () => await second.SqlAsync("SELECT 1"));
        var parameterized = Assert.ThrowsAsync<InvalidOperationException>(async () => await second.SqlWithParamsAsync("SELECT $1", 1L));
        var http = Assert.ThrowsAsync<InvalidOperationException>(async () => await second.RefreshDatasetAsync("d"));
        Assert.Multiple(() =>
        {
            Assert.That(flight!.Message, Does.Contain("WithFlightAddress"));
            Assert.That(parameterized!.Message, Does.Contain("WithFlightAddress"));
            Assert.That(http!.Message, Does.Contain("WithHttpAddress"));
        });
    }

    [Test]
    public async Task ABuilderBuiltAgainWithoutTls_MakesItsCallsAgain()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        var builder = new SpiceClientBuilder().WithMaxRetries(0).WithTls();
        using var refused = builder.Build();
        Assert.ThrowsAsync<InvalidOperationException>(async () => await refused.SqlAsync("SELECT 1"));

        using var plain = builder.WithTls(false).WithFlightAddress(FlightAddress(app)).Build();

        using var reader = await plain.SqlAsync("SELECT 1");
        Assert.That(state.Calls.Count(c => c.Rpc == DoGetRpc), Is.EqualTo(1));
    }

    [Test]
    public void PlaintextAddresses_WithoutAnyTlsSetting_Build()
    {
        Assert.DoesNotThrow(() => new SpiceClientBuilder()
            .WithFlightAddress("grpc://127.0.0.1:50051")
            .WithHttpAddress("http://127.0.0.1:8090")
            .Build()
            .Dispose());
    }
}
