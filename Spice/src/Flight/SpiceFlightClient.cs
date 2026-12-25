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
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Ipc;
using Grpc.Core;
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

    private static GrpcChannelOptions GetGrpcChannelOptions(string? appId, string? apiKey, string? userAgent, bool useTls, string? tlsClientCertFile = null, string? tlsClientKeyFile = null, string? tlsRootCertFile = null, bool bearerAuth = false)
    {
        var options = new GrpcChannelOptions { MaxReceiveMessageSize = MaxReceiveMessageSize };

        if (apiKey == null || (appId == null && !bearerAuth))
        {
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
                    {
                        if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                        if (cert == null || chain == null) return false;
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(caCert);
                        return chain.Build(new X509Certificate2(cert));
                    };
                }
                options.HttpHandler = handler;
            }
#endif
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
                {
                    if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                    if (cert == null || chain == null) return false;
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(caCert);
                    return chain.Build(new X509Certificate2(cert));
                };
            }
            messageHandler = handler;
        }
        else
#endif
        {
            messageHandler = new HttpClientHandler();
        }
        
        options.HttpClient = new HttpClient(messageHandler)
        {
            DefaultRequestHeaders =
            {
                Authorization = bearerAuth
                    ? AuthHeaderBuilder.BearerAuth(apiKey)
                    : AuthHeaderBuilder.BasicAuth(appId!, apiKey)
            }
        };

        // Add user agent header using common helper
        options.HttpClient.DefaultRequestHeaders.Add("User-Agent", UserAgentHelper.BuildUserAgent(userAgent));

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
        _flightClient = new FlightClient(_channel);

        // A Bearer key is the credential itself and goes out on every call; only a Spice Cloud
        // key is exchanged for a session token through the Basic handshake.
        if (!bearerAuth && appId != null && apiKey != null)
        {
            AuthenticateAsync().GetAwaiter().GetResult();
        }
    }

    private async Task AuthenticateAsync()
    {
        var stream = _flightClient.Handshake();

        Metadata headers;
        try
        {
            headers = await stream.ResponseHeadersAsync.ConfigureAwait(false);
        }
        catch (RpcException ex)
        {
            throw new SpiceException(
                SpiceStatus.FailedToAuthenticate,
                $"Failed to authenticate: {DescribeRpcFailure(ex)}",
                ex);
        }

        // Trailers are only readable once the call has completed. Reading them
        // eagerly throws InvalidOperationException on a handshake that failed,
        // which masks the gRPC status that says what actually went wrong.
        Exception? failure = null;
        var token = headers.Get("authorization");
        if (token == null)
        {
            token = TryGetTrailerToken(stream, out failure);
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
    /// Plans sql with <c>GetFlightInfo</c>, opens the <c>DoGet</c> call for its results, and
    /// returns them as a stream once the runtime has sent the result schema.
    /// </summary>
    /// <param name="sql">The SQL to run</param>
    /// <param name="cancellationToken">
    /// Cancels opening the query: planning, the retries between attempts, and the wait for the
    /// schema. It does not govern the returned stream, which is cancelled by the token passed to
    /// each read or by disposing it.
    /// </param>
    internal async Task<IArrowArrayStream> SqlAsync(string sql, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sql))
        {
            throw new ArgumentException("No SQL provided", nameof(sql));
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The DoGet call outlives this method, so it gets a token of its own rather than the
        // caller's. The caller's token is tied to it only while the query is being opened.
        var callCancellation = new CancellationTokenSource();
        FlightRecordBatchStreamingCall? call = null;
        var handedOff = false;
        try
        {
            FlightArrowArrayStream stream;
            using (cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), callCancellation))
            {
                // Retries cover planning and opening the call. A failure the runtime reports once
                // the call is open, such as a query that fails to execute, is not retried.
                call = await _retryPolicy.ExecuteAsync(async attemptToken =>
                {
                    var descriptor = FlightDescriptor.CreateCommandDescriptor(sql);
                    var flightInfo = await _flightClient.GetInfo(descriptor, null, null, attemptToken).ConfigureAwait(false);

                    var endpoints = flightInfo.Endpoints;
                    if (endpoints.Count == 0)
                    {
                        throw new InvalidOperationException("Failed to get endpoint from flight info");
                    }

                    return _flightClient.GetStream(endpoints[0].Ticket, null, null, callCancellation.Token);
                }, cancellationToken).ConfigureAwait(false);

                stream = await FlightArrowArrayStream.OpenAsync(call, callCancellation).ConfigureAwait(false);
            }

            // A token cancelled just as the schema arrived has already cancelled the call.
            cancellationToken.ThrowIfCancellationRequested();

            // The stream owns the call and its token source from here on.
            handedOff = true;
            return stream;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            // gRPC reports a call that its token cancelled as RpcException. Every method of the
            // client reports cancellation the same way, as OperationCanceledException.
            throw new OperationCanceledException("The query was cancelled before it returned results.", ex, cancellationToken);
        }
        finally
        {
            if (!handedOff)
            {
                call?.Dispose();
                callCancellation.Dispose();
            }
        }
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

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var call = _flightClient.DoAction(action, new Metadata(), null, cancellationToken);

            using var buffer = new MemoryStream();
            while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                var chunk = call.ResponseStream.Current.Body.ToByteArray();
                buffer.Write(chunk, 0, chunk.Length);
            }

            return buffer.ToArray();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            // gRPC reports a call that its token cancelled as RpcException. Every method of the
            // client reports cancellation the same way, as OperationCanceledException.
            throw new OperationCanceledException("The request was cancelled.", ex, cancellationToken);
        }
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
            // FlightClient doesn't implement IDisposable, but its underlying channel does
            _channel?.Dispose();
            _httpClient?.Dispose();
        }

        _disposed = true;
    }
}