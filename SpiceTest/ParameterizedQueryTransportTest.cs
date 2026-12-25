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

using Apache.Arrow;
using Apache.Arrow.Types;
using NUnit.Framework;
using Spice;
using Spice.Errors;
using Spice.Params;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// What a parameterized query puts on the wire, checked against a Flight SQL server hosted in
/// this process: the bound parameter batch, the prepared statement handle, the credentials on
/// every call, the message size limit, and TLS with a private root and a client certificate.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ParameterizedQueryTransportTest
{
    private static readonly string[] ExpectedQueries = { "SELECT $1, $2, $3" };
    private static readonly string[] ExpectedParameterNames = { "$1", "$2", "$3" };
    private static readonly string[] ExpectedUpdatedHandles = { UpdatedHandle };
    private static readonly byte[] LargeBinaryValue = { 1, 2, 3 };
    private static readonly string[] ExpectedPlainQueryCalls = { GetFlightInfoRpc, DoGetRpc };

    /// <summary>
    /// The runtime tells clients apart by the first product of the user agent, which must be
    /// the SDK's: name, version, then the system in parentheses. The gRPC client's follows.
    /// </summary>
    private const string SdkUserAgentFirst = @"^spice-dotnet/\d+\.\d+\.\d+\.\d+ \([^)]+\) grpc-dotnet/\d";

    private static readonly string[] ExpectedCalls =
    {
        CreatePreparedStatement, DoPutRpc, GetFlightInfoRpc, DoGetRpc, ClosePreparedStatement,
    };

    [Test]
    public async Task BoundParameters_ReachTheServerAsOneRowWithTheirArrowTypes()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync(
            "SELECT $1, $2, $3", 42L, "text", Param.Timestamp(-1L, TimeUnit.Nanosecond));
        Assert.That(stream, Is.Not.Null);
        using var batch = await stream!.ReadNextRecordBatchAsync();
        Assert.That(batch, Is.Not.Null);

        Assert.Multiple(() =>
        {
            Assert.That(state.Queries, Is.EqualTo(ExpectedQueries));
            Assert.That(batch!.Length, Is.EqualTo(1));
            Assert.That(batch.Schema.FieldsList.Select(f => f.Name), Is.EqualTo(ExpectedParameterNames));
            Assert.That(((Int64Array)batch.Column(0)).GetValue(0), Is.EqualTo(42L));
            Assert.That(((StringArray)batch.Column(1)).GetString(0), Is.EqualTo("text"));
            var timestamp = (TimestampType)batch.Schema.GetFieldByIndex(2).DataType;
            Assert.That(timestamp.Unit, Is.EqualTo(TimeUnit.Nanosecond));
            Assert.That(timestamp.Timezone, Is.EqualTo("UTC"));
            Assert.That(((TimestampArray)batch.Column(2)).GetValue(0), Is.EqualTo(-1L));
        });
    }

    [Test]
    public async Task LargeStringAndLargeBinary_ReachTheServerWithTheirValues()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync(
            "SELECT $1, $2", Param.LargeString("héllo"), Param.LargeBinary(LargeBinaryValue));
        using var batch = await stream!.ReadNextRecordBatchAsync();
        Assert.That(batch, Is.Not.Null);

        Assert.Multiple(() =>
        {
            Assert.That(batch!.Schema.GetFieldByIndex(0).DataType, Is.InstanceOf<LargeStringType>());
            Assert.That(batch.Schema.GetFieldByIndex(1).DataType, Is.InstanceOf<LargeBinaryType>());
            Assert.That(((LargeStringArray)batch.Column(0)).GetString(0), Is.EqualTo("héllo"));
            Assert.That(((LargeBinaryArray)batch.Column(1)).GetBytes(0).ToArray(), Is.EqualTo(LargeBinaryValue));
        });
    }

    [Test]
    public async Task QueryWithoutParameters_BindsNothing()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync("SELECT 1");
        using var batch = await stream!.ReadNextRecordBatchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(batch!.Length, Is.EqualTo(1));
            Assert.That(state.Calls.Select(c => c.Rpc), Does.Not.Contain(DoPutRpc));
        });
    }

    [Test]
    public async Task HandleReturnedByDoPut_ReplacesTheFirstHandle()
    {
        // Flight SQL: once a server answers the DoPut with a handle, "all subsequent requests
        // for this prepared statement must use this new handle".
        var state = new ServerState { ReturnUpdatedHandle = true };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        using (var stream = await client.SqlWithParamsAsync("SELECT $1", 7L))
        using (var batch = await stream!.ReadNextRecordBatchAsync())
        {
            Assert.That(((Int64Array)batch!.Column(0)).GetValue(0), Is.EqualTo(7L));
        }

        await WaitForAsync(() => !state.ClosedHandles.IsEmpty);
        Assert.Multiple(() =>
        {
            Assert.That(state.ExecutedHandles, Is.EqualTo(ExpectedUpdatedHandles));
            Assert.That(state.ClosedHandles, Is.EqualTo(ExpectedUpdatedHandles));
        });
    }

    [Test]
    public async Task EveryCall_CarriesTheBearerKeyAndTheUserAgent()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithApiKey("plain-test-key")
            .WithMaxRetries(0)
            .Build();

        using (var stream = await client.SqlWithParamsAsync("SELECT $1", 1L))
        using (await stream!.ReadNextRecordBatchAsync())
        {
        }

        await WaitForAsync(() => state.Calls.Any(c => c.Rpc == ClosePreparedStatement));
        var calls = state.Calls.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(calls.Select(c => c.Rpc), Is.EquivalentTo(ExpectedCalls));
            Assert.That(calls.Select(c => c.Authorization), Has.All.EqualTo("Bearer plain-test-key"));
            Assert.That(calls.Select(c => c.UserAgent), Has.All.Matches(SdkUserAgentFirst));
        });
    }

    [Test]
    public async Task WithoutAKey_EveryCallCarriesTheUserAgent()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        using (var stream = await client.SqlWithParamsAsync("SELECT $1", 1L))
        using (await stream!.ReadNextRecordBatchAsync())
        {
        }

        using (var reader = await client.SqlAsync("SELECT 1"))
        {
            Assert.That(await reader.MoveNext(CancellationToken.None), Is.True);
        }

        await WaitForAsync(() => state.Calls.Any(c => c.Rpc == ClosePreparedStatement));
        var calls = state.Calls.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(calls, Has.Length.EqualTo(ExpectedCalls.Length + 2));
            Assert.That(calls.Select(c => c.Authorization), Has.All.Null);
            Assert.That(calls.Select(c => c.UserAgent), Has.All.Matches(SdkUserAgentFirst));
        });
    }

    [Test]
    public async Task SqlAsync_CarriesTheBearerKeyAndTheUserAgent()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithApiKey("plain-test-key")
            .WithMaxRetries(0)
            .Build();

        using (var reader = await client.SqlAsync("SELECT 1"))
        {
            Assert.That(await reader.MoveNext(CancellationToken.None), Is.True);
        }

        var calls = state.Calls.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(calls.Select(c => c.Rpc), Is.EqualTo(ExpectedPlainQueryCalls));
            Assert.That(calls.Select(c => c.Authorization), Has.All.EqualTo("Bearer plain-test-key"));
            Assert.That(calls.Select(c => c.UserAgent), Has.All.Matches(SdkUserAgentFirst));
        });
    }

    [Test]
    public async Task ACustomUserAgent_ComesBeforeTheSdkUserAgent()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithUserAgent("my-app/1.2")
            .WithMaxRetries(0)
            .Build();

        using (var reader = await client.SqlAsync("SELECT 1"))
        {
            Assert.That(await reader.MoveNext(CancellationToken.None), Is.True);
        }

        Assert.That(
            state.Calls.Select(c => c.UserAgent),
            Has.All.Matches(@"^my-app/1\.2 spice-dotnet/\d+\.\d+\.\d+\.\d+ \([^)]+\) grpc-dotnet/\d"));
    }

    [Test]
    public async Task ReadsABatchLargerThan16MiB()
    {
        var state = new ServerState { Result = ResultKind.Wide };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync("SELECT * FROM wide WHERE id >= $1", 0L);
        long rows = 0;
        long bytes = 0;
        while (true)
        {
            using var batch = await stream!.ReadNextRecordBatchAsync();
            if (batch is null)
            {
                break;
            }

            rows += batch.Length;
            bytes += ((StringArray)batch.Column(1)).ValueBuffer.Length;
        }

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(ServerState.WideRows));
            Assert.That(bytes, Is.GreaterThan(16L * 1024 * 1024));
        });
    }

    [Test]
    public async Task OverTls_WithAPrivateRootAndAClientCertificate_Succeeds()
    {
        using var pki = new TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki.ServerCert, pki.CaCert, requireClientCertificate: true);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithTlsClientCertificate(pki.ClientCertFile, pki.ClientKeyFile)
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync("SELECT $1", 5L);
        using var batch = await stream!.ReadNextRecordBatchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(((Int64Array)batch!.Column(0)).GetValue(0), Is.EqualTo(5L));
            Assert.That(state.ClientCertificateSubjects, Has.All.EqualTo("CN=spice-dotnet-test-client"));
            Assert.That(state.ClientCertificateSubjects, Is.Not.Empty);
            Assert.That(state.Calls.Select(c => c.UserAgent), Has.All.Matches(SdkUserAgentFirst));
        });
    }

    [Test]
    public async Task OverTls_WithAPrivateRoot_Succeeds_WhenNoClientCertificateIsRequired()
    {
        using var pki = new TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki.ServerCert, pki.CaCert, requireClientCertificate: false);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync("SELECT $1", 6L);
        using var batch = await stream!.ReadNextRecordBatchAsync();

        Assert.That(((Int64Array)batch!.Column(0)).GetValue(0), Is.EqualTo(6L));
    }

    [Test]
    public async Task OverTls_WithoutTheClientCertificate_Fails_WhenTheServerRequiresOne()
    {
        using var pki = new TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki.ServerCert, pki.CaCert, requireClientCertificate: true);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithMaxRetries(0)
            .Build();

        Assert.That(async () => await client.SqlWithParamsAsync("SELECT $1", 5L), Throws.InstanceOf<SpiceException>());
        Assert.That(state.Calls, Is.Empty);
    }

    [Test]
    public async Task OverTls_WithoutThePrivateRoot_Fails()
    {
        using var pki = new TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki.ServerCert, pki.CaCert, requireClientCertificate: false);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithMaxRetries(0)
            .Build();

        Assert.That(async () => await client.SqlWithParamsAsync("SELECT $1", 5L), Throws.InstanceOf<SpiceException>());
        Assert.That(state.Calls, Is.Empty);
    }

    // A private root vouches for the chain, not for the name: the certificate must still be
    // for the host the client connects to (RFC 9110 section 4.3.4, RFC 9525).
    [Test]
    public async Task OverTls_ACertificateForAnotherHost_IsRefused_ForAParameterizedQuery()
    {
        using var pki = new TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki.OtherHostServerCert, pki.CaCert, requireClientCertificate: false);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithMaxRetries(0)
            .Build();

        Assert.That(async () => await client.SqlWithParamsAsync("SELECT $1", 5L), Throws.InstanceOf<SpiceException>());
        Assert.That(state.Calls, Is.Empty);
    }

    [Test]
    public async Task OverTls_ACertificateForAnotherHost_IsRefused_ForSqlAsync()
    {
        using var pki = new TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki.OtherHostServerCert, pki.CaCert, requireClientCertificate: false);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(app, tls: true))
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithMaxRetries(0)
            .Build();

        Assert.That(async () => await client.SqlAsync("SELECT 1"), Throws.InstanceOf<SpiceException>());
        Assert.That(state.Calls, Is.Empty);
    }
}
