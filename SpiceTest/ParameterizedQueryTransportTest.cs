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

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Server;
using Apache.Arrow.Types;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Spice;
using Spice.Params;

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
    private const string FirstHandle = "handle-1";
    private const string UpdatedHandle = "handle-2";

    private static readonly string[] ExpectedQueries = { "SELECT $1, $2, $3" };
    private static readonly string[] ExpectedParameterNames = { "$1", "$2", "$3" };
    private static readonly string[] ExpectedUpdatedHandles = { UpdatedHandle };
    private static readonly byte[] LargeBinaryValue = { 1, 2, 3 };
    private static readonly string[] ExpectedCalls =
    {
        "DoAction:CreatePreparedStatement", "DoPut", "GetFlightInfo", "DoGet", "DoAction:ClosePreparedStatement",
    };

    [Test]
    public async Task BoundParameters_ReachTheServerAsOneRowWithTheirArrowTypes()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc://{new Uri(app.Urls.First()).Authority}")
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
            .WithFlightAddress($"grpc://{new Uri(app.Urls.First()).Authority}")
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
            .WithFlightAddress($"grpc://{new Uri(app.Urls.First()).Authority}")
            .WithMaxRetries(0)
            .Build();

        using var stream = await client.SqlWithParamsAsync("SELECT 1");
        using var batch = await stream!.ReadNextRecordBatchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(batch!.Length, Is.EqualTo(1));
            Assert.That(state.Calls.Select(c => c.Rpc), Does.Not.Contain("DoPut"));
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
            .WithFlightAddress($"grpc://{new Uri(app.Urls.First()).Authority}")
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
    public async Task EveryCall_CarriesTheBearerKey()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc://{new Uri(app.Urls.First()).Authority}")
            .WithApiKey("plain-test-key")
            .WithMaxRetries(0)
            .Build();

        using (var stream = await client.SqlWithParamsAsync("SELECT $1", 1L))
        using (await stream!.ReadNextRecordBatchAsync())
        {
        }

        await WaitForAsync(() => state.Calls.Any(c => c.Rpc == "DoAction:ClosePreparedStatement"));
        var calls = state.Calls.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(calls.Select(c => c.Rpc), Is.EquivalentTo(ExpectedCalls));
            Assert.That(calls.Select(c => c.Authorization), Has.All.EqualTo("Bearer plain-test-key"));
        });
    }

    [Test]
    public async Task ReadsABatchLargerThan16MiB()
    {
        var state = new ServerState { Result = ResultKind.Wide };
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc://{new Uri(app.Urls.First()).Authority}")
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
        using var pki = new MtlsTest.TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki, requireClientCertificate: true);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc+tls://127.0.0.1:{new Uri(app.Urls.First()).Port}")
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
        });
    }

    [Test]
    public async Task OverTls_WithAPrivateRoot_Succeeds_WhenNoClientCertificateIsRequired()
    {
        using var pki = new MtlsTest.TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki, requireClientCertificate: false);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc+tls://127.0.0.1:{new Uri(app.Urls.First()).Port}")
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
        using var pki = new MtlsTest.TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki, requireClientCertificate: true);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc+tls://127.0.0.1:{new Uri(app.Urls.First()).Port}")
            .WithTlsRootCertificate(pki.CaCertFile)
            .WithMaxRetries(0)
            .Build();

        Assert.That(async () => await client.SqlWithParamsAsync("SELECT $1", 5L), Throws.InstanceOf<RpcException>());
        Assert.That(state.Calls, Is.Empty);
    }

    [Test]
    public async Task OverTls_WithoutThePrivateRoot_Fails()
    {
        using var pki = new MtlsTest.TestPki();
        var state = new ServerState();
        await using var app = await StartServerAsync(state, pki, requireClientCertificate: false);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress($"grpc+tls://127.0.0.1:{new Uri(app.Urls.First()).Port}")
            .WithMaxRetries(0)
            .Build();

        Assert.That(async () => await client.SqlWithParamsAsync("SELECT $1", 5L), Throws.InstanceOf<RpcException>());
        Assert.That(state.Calls, Is.Empty);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }
    }

    private enum ResultKind
    {
        /// <summary>Return the bound parameter batch as the result.</summary>
        EchoParameters,
        Fixed,
        Wide,
    }

    private sealed record Call(string Rpc, string? Authorization, string? UserAgent);

    private sealed class ServerState
    {
        public const int WideRows = 80_000;

        public ResultKind Result { get; init; } = ResultKind.EchoParameters;
        public bool ReturnUpdatedHandle { get; init; }
        public ConcurrentQueue<Call> Calls { get; } = new();
        public ConcurrentQueue<string> Queries { get; } = new();
        public ConcurrentQueue<string> ExecutedHandles { get; } = new();
        public ConcurrentQueue<string> ClosedHandles { get; } = new();
        public ConcurrentQueue<string> ClientCertificateSubjects { get; } = new();
        public RecordBatch? Bound { get; set; }
    }

    private static async Task<WebApplication> StartServerAsync(
        ServerState state, MtlsTest.TestPki? pki = null, bool requireClientCertificate = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Limits.MaxRequestBodySize = null;
            o.Listen(IPAddress.Loopback, 0, lo =>
            {
                lo.Protocols = HttpProtocols.Http2;
                if (pki == null)
                {
                    return;
                }

                lo.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = pki.ServerCert,
                    ClientCertificateMode = requireClientCertificate
                        ? ClientCertificateMode.RequireCertificate
                        : ClientCertificateMode.NoCertificate,
                    ClientCertificateValidation = (certificate, _, _) =>
                    {
                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(pki.CaCert);
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        var trusted = chain.Build(certificate);
                        if (trusted)
                        {
                            state.ClientCertificateSubjects.Enqueue(certificate.Subject);
                        }

                        return trusted;
                    },
                });
            });
        });
        builder.Services.AddSingleton(state);
        builder.Services.AddGrpc(o => o.MaxSendMessageSize = null).AddFlightServer<FlightSqlServer>();
        var app = builder.Build();
        app.MapFlightEndpoint();
        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    private sealed class FlightSqlServer : FlightServer
    {
        private const string TypeUrlPrefix = "type.googleapis.com/arrow.flight.protocol.sql.";

        private static readonly Schema FixedSchema = new Schema.Builder()
            .Field(f => f.Name("one").DataType(Int64Type.Default))
            .Build();

        private static readonly Lazy<RecordBatch> WideBatch = new(BuildWideBatch);

        private readonly ServerState _state;

        public FlightSqlServer(ServerState state)
        {
            _state = state;
        }

        private static RecordBatch BuildWideBatch()
        {
            var ids = new Int64Array.Builder();
            var payloads = new StringArray.Builder();
            var payload = new string('x', 250);
            for (var i = 0; i < ServerState.WideRows; i++)
            {
                ids.Append(i);
                payloads.Append(payload);
            }

            var schema = new Schema.Builder()
                .Field(f => f.Name("id").DataType(Int64Type.Default))
                .Field(f => f.Name("payload").DataType(StringType.Default))
                .Build();
            return new RecordBatch(schema, new IArrowArray[] { ids.Build(), payloads.Build() }, ServerState.WideRows);
        }

        private void Record(string rpc, ServerCallContext context)
        {
            _state.Calls.Enqueue(new Call(
                rpc,
                context.RequestHeaders.GetValue("authorization"),
                context.RequestHeaders.GetValue("user-agent")));
        }

        private static ByteString HandleMessage(string handle)
        {
            // A message whose only field is `bytes prepared_statement_handle = 1`.
            using var buffer = new MemoryStream();
            using (var output = new CodedOutputStream(buffer, leaveOpen: true))
            {
                output.WriteTag(1, WireFormat.WireType.LengthDelimited);
                output.WriteBytes(ByteString.CopyFromUtf8(handle));
                output.Flush();
            }

            return ByteString.CopyFrom(buffer.ToArray());
        }

        private static string ReadField1(ByteString message)
        {
            var input = message.CreateCodedInput();
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                if (WireFormat.GetTagFieldNumber(tag) == 1)
                {
                    return input.ReadBytes().ToStringUtf8();
                }

                input.SkipLastField();
            }

            return string.Empty;
        }

        private static string ReadHandle(ByteString command, string expectedMessage)
        {
            var any = Any.Parser.ParseFrom(command);
            if (any.TypeUrl != TypeUrlPrefix + expectedMessage)
            {
                throw new RpcException(new Status(StatusCode.Unimplemented, $"no handler for {any.TypeUrl}"));
            }

            return ReadField1(any.Value);
        }

        public override async Task DoAction(FlightAction request, IAsyncStreamWriter<FlightResult> responseStream,
            ServerCallContext context)
        {
            Record("DoAction:" + request.Type, context);
            switch (request.Type)
            {
                case "CreatePreparedStatement":
                    var create = Any.Parser.ParseFrom(request.Body);
                    if (create.TypeUrl != TypeUrlPrefix + "ActionCreatePreparedStatementRequest")
                    {
                        throw new RpcException(new Status(StatusCode.InvalidArgument, $"unexpected {create.TypeUrl}"));
                    }

                    _state.Queries.Enqueue(ReadField1(create.Value));
                    var result = new Any
                    {
                        TypeUrl = TypeUrlPrefix + "ActionCreatePreparedStatementResult",
                        Value = HandleMessage(FirstHandle),
                    };
                    await responseStream.WriteAsync(new FlightResult(result.ToByteString())).ConfigureAwait(false);
                    break;
                case "ClosePreparedStatement":
                    _state.ClosedHandles.Enqueue(ReadHandle(request.Body, "ActionClosePreparedStatementRequest"));
                    break;
                default:
                    throw new RpcException(new Status(StatusCode.Unimplemented, $"no handler for action {request.Type}"));
            }
        }

        public override async Task DoPut(FlightServerRecordBatchStreamReader requestStream,
            IAsyncStreamWriter<FlightPutResult> responseStream, ServerCallContext context)
        {
            Record("DoPut", context);
            var descriptor = await requestStream.FlightDescriptor.ConfigureAwait(false);
            var handle = ReadHandle(descriptor.Command, "CommandPreparedStatementQuery");
            if (handle != FirstHandle)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"unknown handle {handle}"));
            }

            while (await requestStream.MoveNext().ConfigureAwait(false))
            {
                _state.Bound = requestStream.Current;
            }

            if (_state.ReturnUpdatedHandle)
            {
                await responseStream.WriteAsync(new FlightPutResult(HandleMessage(UpdatedHandle))).ConfigureAwait(false);
            }
        }

        public override Task<FlightInfo> GetFlightInfo(FlightDescriptor request, ServerCallContext context)
        {
            Record("GetFlightInfo", context);
            var handle = ReadHandle(request.Command, "CommandPreparedStatementQuery");
            var expected = _state.ReturnUpdatedHandle ? UpdatedHandle : FirstHandle;
            if (handle != expected)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"stale handle {handle}"));
            }

            _state.ExecutedHandles.Enqueue(handle);
            var schema = _state.Result switch
            {
                ResultKind.Wide => WideBatch.Value.Schema,
                ResultKind.Fixed => FixedSchema,
                _ => _state.Bound!.Schema,
            };
            var endpoint = new FlightEndpoint(new FlightTicket("result"), System.Array.Empty<FlightLocation>());
            return Task.FromResult(new FlightInfo(schema, request, new[] { endpoint }, -1, -1));
        }

        public override async Task DoGet(FlightTicket ticket, FlightServerRecordBatchStreamWriter responseStream,
            ServerCallContext context)
        {
            Record("DoGet", context);
            var batch = _state.Result switch
            {
                ResultKind.Wide => WideBatch.Value,
                ResultKind.Fixed => new RecordBatch(
                    FixedSchema, new IArrowArray[] { new Int64Array.Builder().Append(1).Build() }, 1),
                _ => _state.Bound!,
            };
            await responseStream.WriteAsync(batch).ConfigureAwait(false);
        }
    }
}
