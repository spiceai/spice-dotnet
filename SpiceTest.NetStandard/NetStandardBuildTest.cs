/*
Copyright 2024 The Spice.ai OSS Authors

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
using System.Reflection;
using System.Runtime.Versioning;
using Apache.Arrow;
using Apache.Arrow.Types;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Spice;
using Spice.Errors;
using Spice.Params;
using Spice.Search;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// Runs the netstandard2.0 build of the SDK on a current runtime: queries, parameter binding,
/// errors and the user agent work as in the other builds, and custom TLS certificates, which
/// this build cannot apply, are refused when the client is built instead of being dropped
/// without a word.
/// </summary>
[TestFixture]
[NonParallelizable]
public class NetStandardBuildTest
{
    private const string SdkUserAgentFirst = @"^spice-dotnet/\d+\.\d+\.\d+\.\d+ \([^)]+\) grpc-dotnet/\d";

    [Test]
    public void TheSdkUnderTest_IsTheNetStandardBuild()
    {
        var targetFramework = typeof(SpiceClient).Assembly.GetCustomAttribute<TargetFrameworkAttribute>();

        Assert.That(targetFramework?.FrameworkName, Is.EqualTo(".NETStandard,Version=v2.0"));
    }

    [Test]
    public async Task SqlAsync_ReturnsTheResult_AndSendsTheUserAgent()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(0).Build();

        using var reader = await client.SqlAsync("SELECT 1");
        var values = new List<long?>();
        await foreach (var batch in reader)
        {
            using (batch)
            {
                values.Add(((Int64Array)batch.Column(0)).GetValue(0));
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(reader.Schema.FieldsList.Select(f => f.Name).Single(), Is.EqualTo("one"));
            Assert.That(values.Single(), Is.EqualTo(1L));
            Assert.That(state.Calls.Select(c => c.UserAgent), Has.All.Matches(SdkUserAgentFirst));
        });
    }

    [Test]
    public async Task ParameterizedQuery_BindsItsParameters_AndSendsTheKeyAndTheUserAgent()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithApiKey("plain-test-key")
            .WithMaxRetries(0)
            .Build();

        // The test server returns the bound parameters as the result.
        using (var stream = await client.SqlWithParamsAsync(
                   "SELECT $1, $2, $3, $4", 42L, "text", Param.Timestamp(-1L, TimeUnit.Nanosecond), Param.LargeString("héllo")))
        using (var batch = await stream!.ReadNextRecordBatchAsync())
        {
            Assert.That(batch, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(batch!.Length, Is.EqualTo(1));
                Assert.That(((Int64Array)batch.Column(0)).GetValue(0), Is.EqualTo(42L));
                Assert.That(((StringArray)batch.Column(1)).GetString(0), Is.EqualTo("text"));
                Assert.That(((TimestampType)batch.Schema.GetFieldByIndex(2).DataType).Unit, Is.EqualTo(TimeUnit.Nanosecond));
                Assert.That(((TimestampArray)batch.Column(2)).GetValue(0), Is.EqualTo(-1L));
                Assert.That(((LargeStringArray)batch.Column(3)).GetString(0), Is.EqualTo("héllo"));
            });
        }

        await WaitForAsync(() => state.Calls.Any(c => c.Rpc == ClosePreparedStatement));
        var calls = state.Calls.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(calls.Select(c => c.Rpc), Does.Contain(DoPutRpc));
            Assert.That(calls.Select(c => c.Authorization), Has.All.EqualTo("Bearer plain-test-key"));
            Assert.That(calls.Select(c => c.UserAgent), Has.All.Matches(SdkUserAgentFirst));
        });
    }

    [Test]
    public async Task AFailedQuery_ThrowsSpiceException_OnBothPaths()
    {
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.InvalidArgument, "bad sql");
        state.Failures[DoPutRpc] = new Status(StatusCode.InvalidArgument, "bad parameter");
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(0).Build();

        var plain = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELEC 1"));
        var parameterized = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        Assert.Multiple(() =>
        {
            Assert.That(plain!.Status, Is.EqualTo(SpiceStatus.InvalidArgument));
            Assert.That(plain.Message, Is.EqualTo("bad sql"));
            Assert.That(parameterized!.Status, Is.EqualTo(SpiceStatus.InvalidArgument));
            Assert.That(parameterized.Message, Is.EqualTo("bad parameter"));
        });
    }

    [Test]
    public void ValuesOfTypesNetStandardDoesNotHave_CannotBeBound()
    {
        // DateOnly, TimeOnly and Half do not exist in .NET Standard 2.0, so this build has no
        // mapping for them even when the application runs on a runtime that has the types.
        using var client = new SpiceClientBuilder().WithFlightAddress("grpc://127.0.0.1:1").WithMaxRetries(0).Build();

        Assert.Multiple(() =>
        {
            Assert.Catch<ArgumentException>(() => client.SqlWithParamsAsync("SELECT $1", new DateOnly(2026, 1, 2)));
            Assert.Catch<ArgumentException>(() => client.SqlWithParamsAsync("SELECT $1", new TimeOnly(1, 2, 3)));
            Assert.Catch<ArgumentException>(() => client.SqlWithParamsAsync("SELECT $1", (Half)1.5f));
        });
    }

    // HttpRequestException carries no status code in this build, so the status has to come from
    // the response itself.
    [TestCase(403, SpiceStatus.PermissionDenied)]
    [TestCase(404, SpiceStatus.NotFound)]
    [TestCase(503, SpiceStatus.Unavailable)]
    public async Task AFailedHttpRequest_ThrowsSpiceException_WithTheStatusOfTheHttpStatus(int httpStatus, SpiceStatus expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Map("/{**path}", () => Results.Text("{\"error\":\"the runtime's own words\"}", "application/json", statusCode: httpStatus));
        await app.StartAsync();
        using var client = new SpiceClientBuilder().WithHttpAddress(app.Urls.First()).Build();

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SearchAsync(new SearchRequest("text")));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(expected));
            Assert.That(thrown.Message, Does.Contain("the runtime's own words"));
        });
    }

    [Test]
    public void AnHttpRequestToARuntimeThatCannotBeReached_ThrowsSpiceException_Unavailable()
    {
        using var client = new SpiceClientBuilder().WithHttpAddress("http://127.0.0.1:1").Build();

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.GetRuntimeStatusAsync());

        Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Unavailable));
    }

    // This build has no code that applies a custom root or a client certificate. Building a
    // client with one would give a connection the caller did not ask for, so Build() refuses.
    [Test]
    public void Build_WithACustomRootCertificate_IsRefused()
    {
        using var pki = new TestPki();
        var builder = new SpiceClientBuilder()
            .WithFlightAddress("grpc+tls://127.0.0.1:50051")
            .WithTlsRootCertificate(pki.CaCertFile);

        var thrown = Assert.Throws<NotSupportedException>(() => builder.Build());

        Assert.That(thrown!.Message, Does.Contain("WithTlsRootCertificate"));
    }

    [Test]
    public void Build_WithAClientCertificate_IsRefused()
    {
        using var pki = new TestPki();
        var builder = new SpiceClientBuilder()
            .WithFlightAddress("grpc+tls://127.0.0.1:50051")
            .WithTlsClientCertificate(pki.ClientCertFile, pki.ClientKeyFile);

        var thrown = Assert.Throws<NotSupportedException>(() => builder.Build());

        Assert.That(thrown!.Message, Does.Contain("WithTlsClientCertificate"));
    }

    [Test]
    public void Build_WithACustomRootCertificate_IsRefused_ForAnHttpOnlyClientToo()
    {
        using var pki = new TestPki();
        var builder = new SpiceClientBuilder()
            .WithHttpAddress("https://127.0.0.1:8090")
            .WithTlsRootCertificate(pki.CaCertFile);

        Assert.Throws<NotSupportedException>(() => builder.Build());
    }

    // A path that names no file is rejected where it is given, before Build() has the chance
    // to refuse the setting as one this build cannot apply.
    [Test]
    public void ACertificatePathThatIsNull_IsRejectedByTheBuilder()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => new SpiceClientBuilder().WithTlsRootCertificate(null!), Throws.ArgumentNullException);
            Assert.That(() => new SpiceClientBuilder().WithTlsClientCertificate(null!, null!), Throws.ArgumentNullException);
            Assert.That(() => new SpiceClientBuilder().WithTlsRootCertificate(" "), Throws.ArgumentException);
        });
    }

    [Test]
    public async Task EachBuild_ReturnsAClientOfItsOwn()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        var builder = new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(0);

        var first = builder.Build();
        using var second = builder.Build();
        first.Dispose();

        Assert.That(second, Is.Not.SameAs(first));
        using var reader = await second.SqlAsync("SELECT 1");
        Assert.That(state.Calls.Count(call => call.Rpc == DoGetRpc), Is.EqualTo(1));
    }

    // The HTTP address was not set, and its default has no TLS: with a Flight address that has
    // TLS, a call to it is refused instead of carrying the key in plaintext.
    [Test]
    public void AFlightAddressWithTls_AndNoHttpAddress_RefusesHttpCalls()
    {
        using var client = new SpiceClientBuilder()
            .WithFlightAddress("grpc+tls://127.0.0.1:50051")
            .WithApiKey("plain-key")
            .Build();

        var thrown = Assert.ThrowsAsync<InvalidOperationException>(async () => await client.IsSpiceReadyAsync());

        Assert.That(thrown!.Message, Does.Contain("WithHttpAddress"));
    }

    [Test]
    public async Task OverTls_AServerWithAPrivateRootIsNotTrusted()
    {
        // Without a custom root, this build verifies the server against the system trust
        // store, like the other builds: a server with a private root is refused.
        using var pki = new TestPki();
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state, pki.ServerCert);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithMaxRetries(0)
            .Build();

        Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));
        Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        Assert.That(state.Calls, Is.Empty);
    }
}
