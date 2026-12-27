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

using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Ipc;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Polly.Retry;
using Spice.Auth;
using Spice.Common;
using Spice.Errors;
using Spice.Query;

namespace Spice.Flight;

internal class SpiceFlightClient : IDisposable
{
    private readonly FlightClient _flightClient;
    private readonly GrpcChannel _channel;
    private readonly HttpClient? _httpClient;
    private readonly AsyncRetryPolicy _retryPolicy;

    /// <summary>
    /// The largest Flight message the client accepts: 100 MiB, the limit the runtime applies to
    /// Flight messages it receives. The runtime sends each record batch as one message, so a batch
    /// of wide rows can exceed gRPC's default of 4 MiB and fail with RESOURCE_EXHAUSTED.
    /// </summary>
    internal const int MaxReceiveMessageSize = 100 * 1024 * 1024;

    /// <summary>
    /// How long the SDK waits for the runtime to close a prepared statement. Closing is a courtesy
    /// to the runtime, so a runtime that does not answer must not hold a call open for ever.
    /// </summary>
    internal static readonly TimeSpan CloseStatementTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long <see cref="Dispose()"/> waits for closes of prepared statements that are still on
    /// their way. A close takes one round trip; a runtime that does not answer must not hold a
    /// dispose for long.
    /// </summary>
    internal TimeSpan CloseDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private readonly HashSet<Task> _pendingCloses = new();

    /// <summary>
    /// How long a sign-in that carried no token in its headers may take to end. Without a bound,
    /// a runtime that never ends it would hold <c>Build()</c> forever.
    /// </summary>
    internal static TimeSpan SignInCompletionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the whole sign-in may take. <c>Build()</c> takes no token, so a runtime that
    /// accepts the connection and never answers would otherwise hold it forever.
    /// </summary>
    internal static TimeSpan SignInTimeout { get; set; } = TimeSpan.FromSeconds(100);

    internal static GrpcChannelOptions GetGrpcChannelOptions(string? appId, string? apiKey, string? userAgent, bool useTls, string? tlsClientCertFile = null, string? tlsClientKeyFile = null, string? tlsRootCertFile = null, bool bearerAuth = false)
    {
        var options = new GrpcChannelOptions { MaxReceiveMessageSize = MaxReceiveMessageSize };
        var sdkUserAgent = UserAgentHelper.BuildUserAgent(userAgent);

        if (apiKey == null || (appId == null && !bearerAuth))
        {
            HttpMessageHandler? transport = null;

            // For non-authenticated connections, set credentials based on TLS preference
            if (!useTls)
            {
                options.Credentials = ChannelCredentials.Insecure;
            }
#if NET8_0_OR_GREATER
            else
            {
                // Configure HttpHandler for TLS on macOS (.NET 8.0+)
                var handler = new SocketsHttpHandler
                {
                    EnableMultipleHttp2Connections = true,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                };
                if (tlsClientCertFile != null && tlsClientKeyFile != null)
                {
                    var clientCert = ClientCertificateLoader.LoadForClientAuth(tlsClientCertFile, tlsClientKeyFile);
                    handler.SslOptions.ClientCertificates = new X509Certificate2Collection { clientCert };
                }
                if (tlsRootCertFile != null)
                {
                    #pragma warning disable SYSLIB0057
                    var caCert = new X509Certificate2(tlsRootCertFile);
#pragma warning restore SYSLIB0057
                    handler.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
                        CustomRootCertificateValidator.Validate(caCert, cert, chain, errors);
                }
                transport = handler;
            }
#endif

            // Where the SDK configures no transport, use the one the gRPC client would create
            // itself, so that the user agent handler can sit on top of it.
#if NET8_0_OR_GREATER
            transport ??= new SocketsHttpHandler { EnableMultipleHttp2Connections = true };
#else
            // .NET Framework has no HTTP/2 in HttpClientHandler: the gRPC client keeps choosing
            // the transport there, as before.
            if (!System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription
                    .StartsWith(".NET Framework", StringComparison.Ordinal))
            {
                transport = new HttpClientHandler();
            }
#endif
            if (transport != null)
            {
                // The channel owns this handler: it is disposed with the channel.
                options.HttpHandler = new UserAgentHandler(sdkUserAgent, transport);
                options.DisposeHttpClient = true;
            }

            return options;
        }

        // Set TLS credentials for authenticated connections
        options.Credentials = useTls ? ChannelCredentials.SecureSsl : ChannelCredentials.Insecure;
        
        // Configure HttpHandler for TLS on macOS (.NET 8.0+)
        HttpMessageHandler messageHandler;
#if NET8_0_OR_GREATER
        if (useTls)
        {
            var handler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            if (tlsClientCertFile != null && tlsClientKeyFile != null)
            {
                var clientCert = ClientCertificateLoader.LoadForClientAuth(tlsClientCertFile, tlsClientKeyFile);
                handler.SslOptions.ClientCertificates = new X509Certificate2Collection { clientCert };
            }
            if (tlsRootCertFile != null)
            {
                #pragma warning disable SYSLIB0057
                    var caCert = new X509Certificate2(tlsRootCertFile);
#pragma warning restore SYSLIB0057
                handler.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
                    CustomRootCertificateValidator.Validate(caCert, cert, chain, errors);
            }
            messageHandler = handler;
        }
        else
#endif
        {
            messageHandler = new HttpClientHandler();
        }
        
        options.HttpClient = new HttpClient(new UserAgentHandler(sdkUserAgent, messageHandler))
        {
            // HttpClient's default of 100 seconds would end a call the runtime is slow to answer.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            DefaultRequestHeaders =
            {
                Authorization = bearerAuth
                    ? AuthHeaderBuilder.BearerAuth(apiKey)
                    : AuthHeaderBuilder.BasicAuth(appId!, apiKey)
            }
        };

        return options;
    }

    private static Metadata.Entry? GetAuthToken(Metadata responseHeaders, Metadata trailers)
    {
        return responseHeaders.Get("authorization") ?? trailers.Get("authorization");
    }

    internal SpiceFlightClient(string address, int maxRetries, string? appId, string? apiKey, string? userAgent, bool useTls, string? tlsClientCertFile = null, string? tlsClientKeyFile = null, string? tlsRootCertFile = null, bool bearerAuth = false)
    {
        _retryPolicy = RetryPolicyFactory.CreateRpcRetryPolicy(
            maxRetries,
            (ex, ts, attempt) => RetryPolicyFactory.LogRetry("Flight", ex, ts, attempt));

        var options = GetGrpcChannelOptions(appId, apiKey, userAgent, useTls, tlsClientCertFile, tlsClientKeyFile, tlsRootCertFile, bearerAuth);
        _httpClient = options.HttpClient;

        _channel = GrpcChannel.ForAddress(address, options);

        // Every query call goes through the interceptor, which turns a failure of the transport
        // into the exception the SDK throws. The handshake reports its own failures.
        _flightClient = new FlightClient(_channel.Intercept(new ErrorMappingInterceptor()));

        // A Bearer key is the credential itself and goes out on every call; only a Spice Cloud
        // key is exchanged for a session token through the Basic handshake.
        if (!bearerAuth && appId != null && apiKey != null)
        {
            AuthenticateAsync().GetAwaiter().GetResult();
        }
    }

    private async Task AuthenticateAsync()
    {
        using var bound = new CancellationTokenSource(SignInTimeout);
        var stream = new FlightClient(_channel).Handshake(new Metadata(), null, bound.Token);

        Metadata.Entry? token;
        Exception? failure = null;
        try
        {
            var headers = await stream.ResponseHeadersAsync.ConfigureAwait(false);
            token = headers.Get("authorization");
            if (token == null)
            {
                // No token in the headers: the runtime has either refused the sign-in or sends
                // the token in the trailers. Both are known only once the call has ended, so see
                // it to its end. A call that failed ends with the status that says why.
                token = await ReadTrailerTokenAsync(stream).ConfigureAwait(false);
                if (token == null)
                {
                    token = TryGetTrailerToken(stream, out failure);
                }
            }
        }
        catch (RpcException ex) when (bound.IsCancellationRequested)
        {
            stream.Dispose();
            throw new SpiceException(
                SpiceStatus.DeadlineExceeded,
                $"Failed to sign in: the runtime did not complete the sign-in within {SignInTimeout.TotalSeconds:0.###} seconds.",
                ex);
        }
        catch (RpcException ex)
        {
            throw SignInFailure(ex);
        }

        if (token == null || _httpClient == null)
        {
            var reason = DescribeAuthFailure(failure);

            throw new SpiceException(
                SpiceStatus.FailedToAuthenticate,
                $"Failed to authenticate: {reason} Check that the API key is valid for this endpoint.",
                failure);
        }

        _httpClient.DefaultRequestHeaders.Authorization = AuthenticationHeaderValue.Parse(token.Value);
    }

    /// <summary>
    /// Sees a handshake that carried no token in its headers to its end, bounded by
    /// <see cref="SignInCompletionTimeout"/>, and reads the token from its trailers.
    /// </summary>
    /// <returns>The token entry, or null when the call ended without one</returns>
    /// <exception cref="RpcException">Thrown with the status of a handshake that failed</exception>
    /// <exception cref="SpiceException">Thrown when the runtime does not end the handshake in time</exception>
    private static async Task<Metadata.Entry?> ReadTrailerTokenAsync(
        AsyncDuplexStreamingCall<FlightHandshakeRequest, FlightHandshakeResponse> stream)
    {
        using var bound = new CancellationTokenSource(SignInCompletionTimeout);
        try
        {
            await stream.RequestStream.CompleteAsync().ConfigureAwait(false);
            while (await stream.ResponseStream.MoveNext(bound.Token).ConfigureAwait(false))
            {
            }
        }
        catch (Exception ex) when (bound.IsCancellationRequested && ex is RpcException or OperationCanceledException)
        {
            stream.Dispose();
            throw new SpiceException(
                SpiceStatus.DeadlineExceeded,
                $"Failed to sign in: the runtime sent no authorization token and did not end the sign-in within {SignInCompletionTimeout.TotalSeconds:0.###} seconds.",
                ex);
        }

        return TryGetTrailerToken(stream, out _);
    }

    /// <summary>
    /// Creates the exception for a handshake the transport reports as failed. Only a runtime
    /// that refuses the key is <see cref="SpiceStatus.FailedToAuthenticate"/>; any other failure,
    /// such as a runtime that cannot be reached, keeps its own status, as on every other call.
    /// </summary>
    private static SpiceException SignInFailure(RpcException ex)
    {
        var status = TransportErrors.ToSpiceStatus(ex.StatusCode);
        var what = status == SpiceStatus.FailedToAuthenticate ? "Failed to authenticate" : "Failed to sign in";
        return new SpiceException(status, $"{what}: {DescribeRpcFailure(ex)}", ex);
    }

    /// <summary>
    /// Reads the authorization token from the handshake trailers, if the call
    /// completed far enough for them to be available.
    /// </summary>
    /// <param name="stream">The handshake call</param>
    /// <param name="failure">The failure that prevented reading the trailers, if any</param>
    /// <returns>The token entry, or null</returns>
    internal static Metadata.Entry? TryGetTrailerToken(
        AsyncDuplexStreamingCall<FlightHandshakeRequest, FlightHandshakeResponse> stream,
        out Exception? failure)
    {
        failure = null;
        try
        {
            return stream.GetTrailers().Get("authorization");
        }
        catch (RpcException ex)
        {
            failure = ex;
            return null;
        }
        catch (InvalidOperationException ex)
        {
            // The handshake never completed, so there are no trailers to read.
            failure = ex;
            return null;
        }
    }

    /// <summary>
    /// Renders a gRPC failure as something a caller can act on.
    /// </summary>
    /// <param name="ex">The gRPC exception</param>
    /// <returns>A short description of the failure</returns>
    private static string DescribeRpcFailure(RpcException ex)
    {
        var detail = string.IsNullOrWhiteSpace(ex.Status.Detail) ? ex.Message : ex.Status.Detail;
        return $"{ex.StatusCode} - {detail}.";
    }

    /// <summary>
    /// Renders why the auth token could not be obtained as something a caller can act on.
    /// </summary>
    /// <param name="failure">The failure captured while trying to read the token, if any</param>
    /// <returns>A short description of the failure</returns>
    internal static string DescribeAuthFailure(Exception? failure)
    {
        return failure switch
        {
            null => "the runtime returned no authorization token.",
            RpcException rpcEx => DescribeRpcFailure(rpcEx),
            _ => "the handshake did not complete before trailers could be read."
        };
    }

    /// <summary>
    /// Asks the runtime for the result of sql with GetFlightInfo and reads it with DoGet.
    /// </summary>
    /// <param name="sql">The SQL to run</param>
    /// <param name="cancellationToken">
    /// Cancels starting the query: the request for the result, the waits between retries, and
    /// the wait for the schema. It does not govern the returned reader.
    /// </param>
    internal async Task<QueryResultReader> SqlAsync(string sql, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sql))
        {
            throw new ArgumentException("No SQL provided", nameof(sql));
        }

        // Asking for the ticket is repeated when it fails with a status that may be temporary.
        // Fetching the result is not: a failure there does not say whether the runtime ran the
        // statement, and one that changes data must not be sent twice.
        var ticket = await _retryPolicy.ExecuteAsync(async attemptToken =>
        {
            var descriptor = FlightDescriptor.CreateCommandDescriptor(sql);
            var flightInfo = await _flightClient.GetInfo(descriptor, new Metadata(), null, attemptToken)
                .ConfigureAwait(false);

            var endpoints = flightInfo.Endpoints;
            if (endpoints.Count == 0)
            {
                throw new SpiceException(SpiceStatus.Internal, "The runtime returned no endpoint for the query.");
            }

            return endpoints[0].Ticket;
        }, cancellationToken).ConfigureAwait(false);

        return await OpenResultAsync(ticket, onDispose: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a parameterized query as a Flight SQL prepared statement: create the statement,
    /// bind the parameter batch with DoPut, ask for its result with GetFlightInfo and read the
    /// result with DoGet. It uses the same channel, credentials and limits as <see cref="SqlAsync"/>.
    /// </summary>
    /// <param name="sql">SQL with positional placeholders ($1, $2, ...)</param>
    /// <param name="parameters">One row holding the parameter values, or null for none</param>
    /// <param name="cancellationToken">
    /// Cancels starting the query: each call to the runtime up to the one that reads the result,
    /// the waits between retries, and the wait for the schema. A statement that was created is
    /// still closed. It does not govern the returned reader.
    /// </param>
    internal async Task<QueryResultReader> SqlWithParamsAsync(
        string sql, RecordBatch? parameters, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sql))
        {
            throw new ArgumentException("No SQL provided", nameof(sql));
        }

        // Creating the statement, binding its parameters and asking for the ticket are repeated,
        // from the start, when one of them fails with a status that may be temporary. Fetching
        // the result is not, for the reason given in SqlAsync.
        var (statement, ticket) = await _retryPolicy.ExecuteAsync(async attemptToken =>
        {
            var handle = await CreatePreparedStatementAsync(sql, attemptToken).ConfigureAwait(false);
            try
            {
                if (parameters != null)
                {
                    // The runtime may answer the bind with a new handle, and the bind may still
                    // fail after that: the handle to close is the last one it answered with.
                    await BindParametersAsync(handle, parameters, updated => handle = updated, attemptToken)
                        .ConfigureAwait(false);
                }

                var descriptor = FlightDescriptor.CreateCommandDescriptor(FlightSqlMessages.PreparedStatementQuery(handle));
                var flightInfo = await _flightClient.GetInfo(descriptor, new Metadata(), null, attemptToken)
                    .ConfigureAwait(false);
                if (flightInfo.Endpoints.Count == 0)
                {
                    throw new SpiceException(SpiceStatus.Internal, "The runtime returned no endpoint for the query.");
                }

                return (handle, flightInfo.Endpoints[0].Ticket);
            }
            catch
            {
                // The failure that brought us here is the one to report, and at once.
                ClosePreparedStatementInBackground(handle);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            return await OpenResultAsync(
                ticket, () => ClosePreparedStatementInBackground(statement), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ClosePreparedStatementInBackground(statement);
            throw;
        }
    }

    /// <summary>
    /// Starts reading the result behind a ticket. Both query paths end here, so both return
    /// the same stream, with the same cancellation and the same errors.
    /// </summary>
    /// <param name="ticket">The ticket the runtime issued for the result</param>
    /// <param name="onDispose">Runs once when the stream is disposed, and must not block</param>
    /// <param name="cancellationToken">Cancels the wait for the schema, and the call with it</param>
    private async Task<QueryResultReader> OpenResultAsync(
        FlightTicket ticket, Action? onDispose, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The stream owns this source: cancelling it is how a read that is waiting for the
        // next batch gets cancelled. The call outlives this method, so the caller's token is
        // tied to it only until the schema has arrived.
        var callCancellation = new CancellationTokenSource();
        FlightRecordBatchStreamingCall? call = null;
        try
        {
            Schema schema;
            using (cancellationToken.Register(QueryResultReader.CancelCall, callCancellation))
            {
                call = _flightClient.GetStream(ticket, new Metadata(), null, callCancellation.Token);
                schema = await ReadSchemaAsync(call).ConfigureAwait(false);
            }

            // A token cancelled just as the schema arrived has already cancelled the call.
            cancellationToken.ThrowIfCancellationRequested();
            return new QueryResultReader(call, callCancellation, schema, onDispose);
        }
        catch (Exception ex)
        {
            call?.Dispose();
            callCancellation.Dispose();

            // Report the caller's token, not the one the call was started with.
            if (ex is OperationCanceledException cancelled
                && cancellationToken.IsCancellationRequested && cancelled.CancellationToken != cancellationToken)
            {
                throw new OperationCanceledException(cancelled.Message, cancelled.InnerException, cancellationToken);
            }

            throw;
        }
    }

    /// <summary>
    /// Reads the schema that opens a result stream. A stream that ends before its schema, or
    /// opens with something else, is a failure of the runtime: the Flight library reports it
    /// with a bare <see cref="Exception"/>, which the SDK turns into its own.
    /// </summary>
    private static async Task<Schema> ReadSchemaAsync(FlightRecordBatchStreamingCall call)
    {
        try
        {
            return await call.ResponseStream.Schema.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex.GetType() == typeof(Exception))
        {
            throw new SpiceException(
                SpiceStatus.Internal, $"The runtime returned a result the SDK could not read: {ex.Message}.", ex);
        }
    }

    private async Task<ByteString> CreatePreparedStatementAsync(string sql, CancellationToken cancellationToken)
    {
        var action = new FlightAction(
            FlightSqlMessages.CreatePreparedStatementAction, FlightSqlMessages.CreatePreparedStatementRequest(sql));
        using var call = _flightClient.DoAction(action, new Metadata(), null, cancellationToken);

        ByteString? handle = null;
        try
        {
            while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                var body = call.ResponseStream.Current.Body;
                handle ??= ReadFlightSql(() => FlightSqlMessages.ReadCreatePreparedStatementResult(body));
            }
        }
        catch when (handle != null)
        {
            // The runtime answered with the statement before the call failed or was cancelled.
            ClosePreparedStatementInBackground(handle);
            throw;
        }

        return handle ?? throw new SpiceException(SpiceStatus.Internal, "The runtime returned no prepared statement.");
    }

    /// <summary>
    /// Reads a Flight SQL message. One the SDK cannot read is a failure of the runtime, so it
    /// surfaces as the SDK's exception and not as the parser's.
    /// </summary>
    private static T ReadFlightSql<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidOperationException)
        {
            throw new SpiceException(
                SpiceStatus.Internal, "The runtime returned a prepared statement result the SDK could not read.", ex);
        }
    }

    /// <summary>
    /// Binds one row of parameter values. A server may answer the DoPut with a new handle, and
    /// the old one is then no longer valid: <paramref name="onNewHandle"/> is given the handle
    /// to use from here on, as soon as it arrives.
    /// </summary>
    private async Task BindParametersAsync(
        ByteString handle, RecordBatch parameters, Action<ByteString> onNewHandle, CancellationToken cancellationToken)
    {
        var descriptor = FlightDescriptor.CreateCommandDescriptor(FlightSqlMessages.PreparedStatementQuery(handle));
        using var call = _flightClient.StartPut(descriptor, new Metadata(), null, cancellationToken);
        try
        {
            await call.RequestStream.WriteAsync(parameters).ConfigureAwait(false);
            await call.RequestStream.CompleteAsync().ConfigureAwait(false);
        }
        catch (SpiceException)
        {
            // A runtime that refuses the bind ends the call, and a write that is still under way
            // is cancelled with it. Why the call ended is what the runtime answered, and that is
            // on the response: reading it throws the runtime's status.
            while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
            }

            throw;
        }

        while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            var metadata = call.ResponseStream.Current.ApplicationMetadata;
            var updated = ReadFlightSql(() => FlightSqlMessages.ReadDoPutPreparedStatementResult(metadata));
            if (updated != null)
            {
                onNewHandle(updated);
            }
        }
    }

    /// <summary>
    /// Asks the runtime to close a prepared statement, without waiting for the answer. Closing
    /// is a courtesy: the runtime drops the statement with the session anyway. A failure here
    /// must hide neither the result the caller already has nor the error that is on its way,
    /// and the call is bounded by <see cref="CloseStatementTimeout"/>. A client that is disposed
    /// while a close is on its way waits for it, for at most <see cref="CloseDrainTimeout"/>.
    /// </summary>
    private void ClosePreparedStatementInBackground(ByteString handle)
    {
        var close = Task.Run(async () =>
        {
            try
            {
                var action = new FlightAction(
                    FlightSqlMessages.ClosePreparedStatementAction,
                    FlightSqlMessages.ClosePreparedStatementRequest(handle));
                using var call = _flightClient.DoAction(
                    action, new Metadata(), DateTime.UtcNow.Add(CloseStatementTimeout));
                while (await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(false))
                {
                }
            }
            catch (Exception)
            {
            }
        });

        // Dispose waits a moment for the closes that are still on their way.
        lock (_pendingCloses)
        {
            _pendingCloses.Add(close);
        }

        _ = close.ContinueWith(
            done =>
            {
                lock (_pendingCloses)
                {
                    _pendingCloses.Remove(done);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Submits sql for asynchronous execution via Flight DoAction and returns a handle for
    /// polling status and retrieving results. Only available when the runtime is running in
    /// distributed/scheduler mode.
    /// </summary>
    /// <param name="sql">The SQL to run</param>
    /// <param name="parameters">Positionally-bound parameter values, or null for none</param>
    /// <param name="cancellationToken">Token to cancel the submission</param>
    internal async Task<AsyncQuery> QueryAsync(string sql, object? parameters, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sql))
        {
            throw new ArgumentException("No SQL provided", nameof(sql));
        }

        var request = new SubmitAsyncQueryRequest { Sql = sql, Parameters = parameters };
        var body = await DoActionAsync(AsyncQueryActions.Submit, request, cancellationToken).ConfigureAwait(false);

        var response = JsonSerializer.Deserialize<SubmitAsyncQueryResponse>(body)
            ?? throw new InvalidOperationException("Failed to parse the submit-async-query response.");

        return new AsyncQuery(this, response.QueryId, response.Status);
    }

    /// <summary>
    /// Performs a Flight DoAction call with a JSON-encoded request body and returns the
    /// concatenated bodies of every result the runtime streams back.
    /// </summary>
    /// <remarks>
    /// Authentication is already applied at channel-construction time (see
    /// <see cref="AuthenticateAsync"/>), so unlike <see cref="SqlAsync"/>'s retry policy this does
    /// not need a separate auth step per call.
    /// </remarks>
    internal async Task<byte[]> DoActionAsync(string actionType, object request, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(request);
        var action = new FlightAction(actionType, body);

        using var call = _flightClient.DoAction(action, new Metadata(), null, cancellationToken);

        using var buffer = new MemoryStream();
        while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            var chunk = call.ResponseStream.Current.Body.ToByteArray();
            buffer.Write(chunk, 0, chunk.Length);
        }

        return buffer.ToArray();
    }

    private bool _disposed;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            // A close that is still on its way would be cut off with the channel, and the
            // statement would stay open on the runtime until its session ends.
            Task[] pending;
            lock (_pendingCloses)
            {
                pending = _pendingCloses.ToArray();
            }

            if (pending.Length > 0)
            {
                // The closes swallow their own failures, so this only ever runs out of time.
                Task.WaitAll(pending, CloseDrainTimeout);
            }

            // FlightClient doesn't implement IDisposable, but its underlying channel does
            _channel?.Dispose();
            _httpClient?.Dispose();
        }

        _disposed = true;
    }
}