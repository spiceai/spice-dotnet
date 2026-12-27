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

namespace SpiceTest;

/// <summary>
/// A Flight SQL server hosted in the test process. It answers plain SQL commands and prepared
/// statements, records what each call carried, and fails where a test tells it to.
/// </summary>
internal static class FlightSqlTestServer
{
    internal const string FirstHandle = "handle-1";
    internal const string UpdatedHandle = "handle-2";

    /// <summary>The names under which the server records and fails its calls.</summary>
    internal const string CreatePreparedStatement = "DoAction:CreatePreparedStatement";
    internal const string ClosePreparedStatement = "DoAction:ClosePreparedStatement";
    internal const string DoPutRpc = "DoPut";
    internal const string GetFlightInfoRpc = "GetFlightInfo";
    internal const string DoGetRpc = "DoGet";
    internal const string HandshakeRpc = "Handshake";

    // Points in a call at which it has sent its answer and is not over yet. A test names one in
    // ServerState.Failures or ServerState.Holds to fail the call there, or to keep it open.
    internal const string CreatePreparedStatementAnswered = "DoAction:CreatePreparedStatement:answered";
    internal const string DoPutAnswered = "DoPut:answered";

    /// <summary>The session token the server hands out when a client signs in.</summary>
    internal const string SessionToken = "Bearer session-token";

    internal enum ResultKind
    {
        /// <summary>Return the bound parameter batch as the result.</summary>
        EchoParameters,
        Fixed,
        Wide,
    }

    /// <summary>How the server answers a client that signs in.</summary>
    internal enum HandshakeKind
    {
        TokenInHeaders,
        TokenInTrailers,
        NoToken,
        NoTokenAndNeverEnds,
    }

    internal sealed record Call(string Rpc, string? Authorization, string? UserAgent);

    internal sealed class ServerState
    {
        public const int WideRows = 80_000;

        public ResultKind Result { get; init; } = ResultKind.EchoParameters;
        public HandshakeKind Handshake { get; init; } = HandshakeKind.TokenInHeaders;
        public bool ReturnUpdatedHandle { get; init; }

        /// <summary>Fail the named call with this status as soon as it arrives.</summary>
        public ConcurrentDictionary<string, Status> Failures { get; } = new();

        /// <summary>Never answer the named call: keep it open until the client goes away.</summary>
        public ConcurrentDictionary<string, bool> Holds { get; } = new();

        /// <summary>The held calls that the client cancelled.</summary>
        public ConcurrentQueue<string> CancelledCalls { get; } = new();

        /// <summary>The points after an answer that a call has reached.</summary>
        public ConcurrentQueue<string> Answered { get; } = new();

        /// <summary>Send one batch of the result, then fail the stream with this status.</summary>
        public Status? FailAfterFirstBatch { get; init; }

        /// <summary>Send one batch of the result, then keep the stream open until the client goes away.</summary>
        public bool HoldAfterFirstBatch { get; init; }

        /// <summary>How many times to send the result batch.</summary>
        public int Batches { get; init; } = 1;

        /// <summary>End the result stream without sending anything, not even a schema.</summary>
        public bool EmptyResultStream { get; init; }

        /// <summary>Answer CreatePreparedStatement with bytes that are not a Flight SQL message.</summary>
        public bool MalformedCreateResult { get; init; }

        /// <summary>Answer GetFlightInfo without an endpoint.</summary>
        public bool NoEndpoints { get; init; }

        /// <summary>Never answer ClosePreparedStatement: keep the call open until the client goes away.</summary>
        public bool HoldClose { get; init; }

        public ConcurrentQueue<Call> Calls { get; } = new();
        public ConcurrentQueue<string> Queries { get; } = new();
        public ConcurrentQueue<string> ExecutedHandles { get; } = new();
        public ConcurrentQueue<string> ClosedHandles { get; } = new();
        public ConcurrentQueue<string> ClientCertificateSubjects { get; } = new();
        public RecordBatch? Bound { get; set; }
    }

    internal static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts the server on a free loopback port: over plain HTTP/2, or over TLS when
    /// <paramref name="serverCertificate"/> is given.
    /// </summary>
    /// <param name="state">What the server returns, and where it records its calls</param>
    /// <param name="serverCertificate">The certificate to serve TLS with, or null for no TLS</param>
    /// <param name="clientCertificateRoot">The root that client certificates must chain to</param>
    /// <param name="requireClientCertificate">Whether the TLS handshake demands a client certificate</param>
    internal static async Task<WebApplication> StartServerAsync(
        ServerState state,
        X509Certificate2? serverCertificate = null,
        X509Certificate2? clientCertificateRoot = null,
        bool requireClientCertificate = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Limits.MaxRequestBodySize = null;
            o.Listen(IPAddress.Loopback, 0, lo =>
            {
                lo.Protocols = HttpProtocols.Http2;
                if (serverCertificate == null)
                {
                    return;
                }

                lo.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = serverCertificate,
                    ClientCertificateMode = requireClientCertificate
                        ? ClientCertificateMode.RequireCertificate
                        : ClientCertificateMode.NoCertificate,
                    ClientCertificateValidation = (certificate, _, _) =>
                    {
                        if (clientCertificateRoot == null)
                        {
                            return false;
                        }

                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(clientCertificateRoot);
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

    /// <summary>The server's address in the form the SDK's builder takes.</summary>
    internal static string FlightAddress(WebApplication app, bool tls = false)
    {
        var uri = new Uri(app.Urls.First());
        return tls ? $"grpc+tls://127.0.0.1:{uri.Port}" : $"grpc://{uri.Authority}";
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

        private static RecordBatch BuildFixedBatch() =>
            new(FixedSchema, new IArrowArray[] { new Int64Array.Builder().Append(1).Build() }, 1);

        /// <summary>Records the call, then fails it if the test asked for that.</summary>
        private void Begin(string rpc, ServerCallContext context)
        {
            _state.Calls.Enqueue(new Call(
                rpc,
                context.RequestHeaders.GetValue("authorization"),
                context.RequestHeaders.GetValue("user-agent")));

            if (_state.Failures.TryGetValue(rpc, out var failure))
            {
                throw new RpcException(failure);
            }
        }

        /// <summary>Keeps the call open, if the test asked for that, and records that the client cancelled it.</summary>
        private async Task HoldAsync(string rpc, ServerCallContext context)
        {
            if (!_state.Holds.ContainsKey(rpc))
            {
                return;
            }

            try
            {
                await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _state.CancelledCalls.Enqueue(rpc);
                throw;
            }
        }

        /// <summary>The call has sent its answer: fails it now, or keeps it open, if the test asked for that.</summary>
        private async Task AfterAnswerAsync(string point, ServerCallContext context)
        {
            _state.Answered.Enqueue(point);
            if (_state.Failures.TryGetValue(point, out var failure))
            {
                throw new RpcException(failure);
            }

            await HoldAsync(point, context).ConfigureAwait(false);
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

        /// <summary>
        /// Reads the handle out of a Flight SQL command. A command that is not a Flight SQL
        /// message is a plain SQL statement, the way a non-parameterized query sends it.
        /// </summary>
        private static string? TryReadHandle(ByteString command, string expectedMessage)
        {
            Any any;
            try
            {
                any = Any.Parser.ParseFrom(command);
            }
            catch (InvalidProtocolBufferException)
            {
                return null;
            }

            if (!any.TypeUrl.StartsWith(TypeUrlPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            if (any.TypeUrl != TypeUrlPrefix + expectedMessage)
            {
                throw new RpcException(new Status(StatusCode.Unimplemented, $"no handler for {any.TypeUrl}"));
            }

            return ReadField1(any.Value);
        }

        private static string ReadHandle(ByteString command, string expectedMessage) =>
            TryReadHandle(command, expectedMessage)
            ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "expected a Flight SQL command"));

        public override async Task DoAction(FlightAction request, IAsyncStreamWriter<FlightResult> responseStream,
            ServerCallContext context)
        {
            Begin("DoAction:" + request.Type, context);
            switch (request.Type)
            {
                case "CreatePreparedStatement":
                    await HoldAsync(CreatePreparedStatement, context).ConfigureAwait(false);
                    var create = Any.Parser.ParseFrom(request.Body);
                    if (create.TypeUrl != TypeUrlPrefix + "ActionCreatePreparedStatementRequest")
                    {
                        throw new RpcException(new Status(StatusCode.InvalidArgument, $"unexpected {create.TypeUrl}"));
                    }

                    _state.Queries.Enqueue(ReadField1(create.Value));
                    if (_state.MalformedCreateResult)
                    {
                        // A length-delimited field that claims more bytes than follow.
                        await responseStream.WriteAsync(new FlightResult(ByteString.CopyFrom(0x0A, 0x7F, 0x01)))
                            .ConfigureAwait(false);
                        break;
                    }

                    var result = new Any
                    {
                        TypeUrl = TypeUrlPrefix + "ActionCreatePreparedStatementResult",
                        Value = HandleMessage(FirstHandle),
                    };
                    await responseStream.WriteAsync(new FlightResult(result.ToByteString())).ConfigureAwait(false);
                    await AfterAnswerAsync(CreatePreparedStatementAnswered, context).ConfigureAwait(false);
                    break;
                case "ClosePreparedStatement":
                    _state.ClosedHandles.Enqueue(ReadHandle(request.Body, "ActionClosePreparedStatementRequest"));
                    if (_state.HoldClose)
                    {
                        try
                        {
                            await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }

                    break;
                default:
                    throw new RpcException(new Status(StatusCode.Unimplemented, $"no handler for action {request.Type}"));
            }
        }

        public override async Task DoPut(FlightServerRecordBatchStreamReader requestStream,
            IAsyncStreamWriter<FlightPutResult> responseStream, ServerCallContext context)
        {
            Begin(DoPutRpc, context);
            await HoldAsync(DoPutRpc, context).ConfigureAwait(false);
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
                await AfterAnswerAsync(DoPutAnswered, context).ConfigureAwait(false);
            }
        }

        public override async Task Handshake(IAsyncStreamReader<FlightHandshakeRequest> requestStream,
            IAsyncStreamWriter<FlightHandshakeResponse> responseStream, ServerCallContext context)
        {
            Begin(HandshakeRpc, context);
            switch (_state.Handshake)
            {
                case HandshakeKind.TokenInHeaders:
                    await context.WriteResponseHeadersAsync(new Metadata { { "authorization", SessionToken } })
                        .ConfigureAwait(false);
                    break;
                case HandshakeKind.TokenInTrailers:
                    await context.WriteResponseHeadersAsync(new Metadata()).ConfigureAwait(false);
                    context.ResponseTrailers.Add("authorization", SessionToken);
                    break;
                case HandshakeKind.NoToken:
                    await context.WriteResponseHeadersAsync(new Metadata()).ConfigureAwait(false);
                    break;
                default:
                    await context.WriteResponseHeadersAsync(new Metadata()).ConfigureAwait(false);
                    await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        public override async Task<FlightInfo> GetFlightInfo(FlightDescriptor request, ServerCallContext context)
        {
            Begin(GetFlightInfoRpc, context);
            await HoldAsync(GetFlightInfoRpc, context).ConfigureAwait(false);
            var handle = TryReadHandle(request.Command, "CommandPreparedStatementQuery");
            Schema schema;
            if (handle == null)
            {
                // A plain SQL statement.
                _state.Queries.Enqueue(request.Command.ToStringUtf8());
                schema = _state.Result == ResultKind.Wide ? WideBatch.Value.Schema : FixedSchema;
            }
            else
            {
                var expected = _state.ReturnUpdatedHandle ? UpdatedHandle : FirstHandle;
                if (handle != expected)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, $"stale handle {handle}"));
                }

                _state.ExecutedHandles.Enqueue(handle);
                schema = _state.Result switch
                {
                    ResultKind.Wide => WideBatch.Value.Schema,
                    ResultKind.Fixed => FixedSchema,
                    _ => _state.Bound?.Schema ?? FixedSchema,
                };
            }

            var endpoints = _state.NoEndpoints
                ? System.Array.Empty<FlightEndpoint>()
                : new[] { new FlightEndpoint(new FlightTicket("result"), System.Array.Empty<FlightLocation>()) };
            return new FlightInfo(schema, request, endpoints, -1, -1);
        }

        public override async Task DoGet(FlightTicket ticket, FlightServerRecordBatchStreamWriter responseStream,
            ServerCallContext context)
        {
            Begin(DoGetRpc, context);
            await HoldAsync(DoGetRpc, context).ConfigureAwait(false);
            if (_state.EmptyResultStream)
            {
                return;
            }

            var batch = _state.Result switch
            {
                ResultKind.Wide => WideBatch.Value,
                ResultKind.Fixed => BuildFixedBatch(),
                _ => _state.Bound ?? BuildFixedBatch(),
            };
            await responseStream.WriteAsync(batch).ConfigureAwait(false);
            for (var sent = 1; sent < _state.Batches; sent++)
            {
                await responseStream.WriteAsync(batch).ConfigureAwait(false);
            }

            if (_state.FailAfterFirstBatch is { } failure)
            {
                throw new RpcException(failure);
            }

            if (_state.HoldAfterFirstBatch)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }
}
