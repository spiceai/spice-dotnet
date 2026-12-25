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

using Apache.Arrow.Ipc;
using Spice.Adbc;
using Spice.Config;
using Spice.Datasets;
using Spice.Flight;
using Spice.Http;
using Spice.Nsql;
using Spice.Query;
using Spice.Search;
using Spice.Status;

namespace Spice;

/// <summary>
/// A client for a Spice runtime or Spice.ai Cloud. Create one with <see cref="SpiceClientBuilder"/>.
/// </summary>
/// <remarks>
/// A client holds a gRPC channel, an HTTP client and, once a parameterized query has run, a
/// native driver connection. Create one for the lifetime of the application, share it between
/// threads, and dispose it on shutdown.
/// </remarks>
public sealed class SpiceClient : IDisposable
{
    /// <summary>
    /// Creates a client with the default local endpoints. <see cref="SpiceClientBuilder.Build"/>
    /// sets the properties and then calls <see cref="Init"/>.
    /// </summary>
    internal SpiceClient()
    {
    }

    /// <summary>
    /// The application ID, taken from a Spice.ai Cloud API key (<c>appId|key</c>). Null for any other key.
    /// </summary>
    internal string? AppId { get; set; }

    /// <summary>
    /// The API key. Not readable outside the SDK: a client lives as long as the application,
    /// and a secret on a public property ends up in logs and object dumps.
    /// </summary>
    internal string? ApiKey { get; set; }

    /// <summary>
    /// The User-Agent sent with each request, or null for the SDK default.
    /// </summary>
    internal string? UserAgent { get; set; }

    /// <summary>
    /// The address of the runtime's Arrow Flight endpoint, as given to
    /// <see cref="SpiceClientBuilder.WithFlightAddress"/>. Defaults to the local runtime.
    /// </summary>
    public string FlightAddress { get; internal set; } = SpiceDefaultConfigLocal.FlightAddress;

    /// <summary>
    /// The address of the runtime's HTTP endpoint, as given to
    /// <see cref="SpiceClientBuilder.WithHttpAddress"/>. Defaults to the local runtime.
    /// </summary>
    public string HttpAddress { get; internal set; } = SpiceDefaultConfigLocal.HttpAddress;

    /// <summary>
    /// The maximum number of retries for a Flight or parameterized query. Defaults to 3.
    /// </summary>
    internal int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Whether TLS was requested with <see cref="SpiceClientBuilder.WithTls"/>. A
    /// <c>grpc+tls://</c> or <c>https://</c> Flight address also connects over TLS, so this
    /// being false does not mean the connection is plaintext.
    /// </summary>
    internal bool UseTls { get; set; }

    /// <summary>
    /// The path to a PEM-encoded client certificate file for mTLS.
    /// Must be used together with <see cref="TlsClientKeyFile"/>.
    /// </summary>
    internal string? TlsClientCertFile { get; set; }

    /// <summary>
    /// The path to a PEM-encoded client private key file for mTLS.
    /// Must be used together with <see cref="TlsClientCertFile"/>.
    /// </summary>
    internal string? TlsClientKeyFile { get; set; }

    /// <summary>
    /// The path to a PEM-encoded CA certificate file for server verification.
    /// When set, this CA is used instead of the system certificate store.
    /// </summary>
    internal string? TlsRootCertFile { get; set; }

    private SpiceFlightClient? FlightClient { get; set; }
    private SpiceAdbcClient? AdbcClient { get; set; }
    private SpiceHttpClient? HttpClient { get; set; }


    internal void Init()
    {
        // Validate that client cert and key are either both set or both unset
        bool hasCert = !string.IsNullOrEmpty(TlsClientCertFile);
        bool hasKey = !string.IsNullOrEmpty(TlsClientKeyFile);
        if (hasCert != hasKey)
        {
            var missing = hasCert ? nameof(TlsClientKeyFile) : nameof(TlsClientCertFile);
            throw new InvalidOperationException(
                $"Both {nameof(TlsClientCertFile)} and {nameof(TlsClientKeyFile)} must be provided together for mTLS. {missing} is missing.");
        }

        var flightAddress = Common.FlightAddress.Normalize(FlightAddress, UseTls, out var schemeRequiresTls);
        var useTls = UseTls || schemeRequiresTls;
        var bearerAuth = UseBearerAuth;

        FlightClient = new SpiceFlightClient(flightAddress, MaxRetries, AppId, ApiKey, UserAgent, useTls, TlsClientCertFile, TlsClientKeyFile, TlsRootCertFile, bearerAuth);
        AdbcClient = new SpiceAdbcClient(flightAddress, MaxRetries, AppId, ApiKey, UserAgent, useTls, TlsClientCertFile, TlsClientKeyFile, TlsRootCertFile, bearerAuth);
        HttpClient = new SpiceHttpClient(HttpAddress, ApiKey, UserAgent, TlsClientCertFile, TlsClientKeyFile, TlsRootCertFile);
    }

    /// <summary>
    /// Whether Flight calls send the API key directly as a Bearer token instead of exchanging it
    /// through the Flight Basic handshake. Spice OSS runtimes secured with an API key accept only
    /// the direct form, so it is used for plain keys and for any address that is not Spice Cloud.
    /// HTTP calls always send the key as <c>X-API-Key</c>, whatever this returns.
    /// </summary>
    internal bool UseBearerAuth =>
        !string.IsNullOrEmpty(ApiKey) &&
        (string.IsNullOrEmpty(AppId) || !Auth.AuthHeaderBuilder.IsCloudAddress(FlightAddress, UseTls));

    /// <summary>
    /// Runs sql against the Flight endpoint and streams the results back synchronously.
    /// </summary>
    /// <remarks>
    /// The returned stream reads one record batch from the runtime each time
    /// <see cref="IArrowReader.ReadNextRecordBatchAsync"/> is called; results are not buffered.
    /// Dispose it when done. Disposing it before the last batch cancels the call to the runtime.
    ///
    /// <para>
    /// The task completes once the runtime has sent the result schema. A query the runtime
    /// cannot plan throws from this call; one that fails while it runs throws from the read
    /// that meets the failure.
    /// </para>
    ///
    /// <para>
    /// Use <see cref="QueryAsync"/> instead to submit sql for asynchronous execution on the
    /// runtime and poll for completion, which requires the runtime to be running in
    /// distributed/scheduler mode.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// using var results = await client.SqlAsync("SELECT * FROM taxi_trips LIMIT 10", cancellationToken);
    /// while (await results.ReadNextRecordBatchAsync(cancellationToken) is { } batch)
    /// {
    ///     using (batch)
    ///     {
    ///         Console.WriteLine(batch.Length);
    ///     }
    /// }
    /// </code>
    /// </example>
    /// <param name="sql">SQL to be executed against Spice</param>
    /// <param name="cancellationToken">
    /// Token to cancel the query while it is being started. Once the stream is returned, cancel
    /// a read with the token passed to it, or cancel the call by disposing the stream.
    /// </param>
    /// <returns>The query results as a stream of Arrow record batches</returns>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    /// <exception cref="Spice.Errors.SpiceException">Spice exception</exception>
    /// <exception cref="Grpc.Core.RpcException">gRPC exception</exception>
    public Task<IArrowArrayStream> SqlAsync(string sql, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException("FlightClient not initialized");

        return FlightClient.SqlAsync(sql, cancellationToken);
    }

    /// <summary>
    /// Executes a parameterized SQL query synchronously using ADBC (Arrow Database Connectivity).
    /// This is the recommended method for queries with user input to prevent SQL injection.
    /// Parameters should use positional placeholders ($1, $2, etc.) in the SQL query.
    ///
    /// <para>
    /// Parameters can be:
    /// <list type="bullet">
    /// <item><description>Simple .NET values (int, string, bool, etc.) - type will be inferred</description></item>
    /// <item><description>Param instances with explicit type annotation using Param factory methods</description></item>
    /// </list>
    /// </para>
    ///
    /// <example>
    /// <code>
    /// // With automatic type inference
    /// using var result = await client.SqlWithParamsAsync(
    ///     "SELECT * FROM table WHERE id = $1 AND name = $2",
    ///     123, "test");
    ///
    /// // With explicit types
    /// using var typed = await client.SqlWithParamsAsync(
    ///     "SELECT * FROM table WHERE id = $1 AND amount = $2",
    ///     Param.Int32(123), Param.Double(99.99));
    /// </code>
    /// </example>
    /// </summary>
    /// <remarks>
    /// Use <see cref="QueryWithParamsAsync(string, object[])"/> instead to submit the parameterized query for
    /// asynchronous execution on the runtime, which requires distributed/scheduler mode.
    /// </remarks>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values (can be plain values or Param instances)</param>
    /// <returns>The query results as a stream of Arrow record batches. Dispose it when done.</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when parameters is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty, or a parameter is a <see cref="CancellationToken"/></exception>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    public Task<IArrowArrayStream> SqlWithParamsAsync(string sql, params object?[] parameters) =>
        SqlWithParamsCoreAsync(sql, CheckParameters(parameters, nameof(SqlWithParamsAsync)), CancellationToken.None);

    /// <summary>
    /// Executes a parameterized SQL query synchronously using ADBC, with a token to cancel it.
    /// Takes the parameters as a collection so the token can follow them.
    /// </summary>
    /// <remarks>
    /// The ADBC driver runs each step of the query (prepare, then execute) as a blocking call
    /// that cannot be interrupted once it has started. The token is checked before each step and
    /// while waiting to retry; a step that has started runs to its end. Use
    /// <see cref="SqlAsync"/> when a query has to stop the moment it is cancelled.
    /// </remarks>
    /// <example>
    /// <code>
    /// using var results = await client.SqlWithParamsAsync(
    ///     "SELECT * FROM table WHERE id = $1 AND name = $2",
    ///     new object?[] { 123, "test" },
    ///     cancellationToken);
    /// </code>
    /// </example>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values (can be plain values or Param instances), in placeholder order</param>
    /// <param name="cancellationToken">Token to cancel the query</param>
    /// <returns>The query results as a stream of Arrow record batches. Dispose it when done.</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when parameters is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty, or a parameter is a <see cref="CancellationToken"/></exception>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<IArrowArrayStream> SqlWithParamsAsync(string sql, IEnumerable<object?> parameters, CancellationToken cancellationToken = default) =>
        SqlWithParamsCoreAsync(sql, CheckParameters(parameters, nameof(SqlWithParamsAsync)), cancellationToken);

    private Task<IArrowArrayStream> SqlWithParamsCoreAsync(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (AdbcClient == null) throw new InvalidOperationException("AdbcClient not initialized");

        return AdbcClient.SqlWithParamsAsync(sql, parameters, cancellationToken);
    }

    /// <summary>
    /// Copies the parameters of a query into an array and rejects values that cannot be
    /// parameters.
    /// </summary>
    /// <remarks>
    /// A <see cref="CancellationToken"/> passed after the values of a <c>params</c> call binds as
    /// one more parameter: the compiler accepts it, and the query would run without the token.
    /// Rejecting it here names the overload that takes one.
    /// </remarks>
    private static object?[] CheckParameters(IEnumerable<object?> parameters, string methodName)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(parameters);
#else
        if (parameters == null) throw new ArgumentNullException(nameof(parameters));
#endif

        // The copy keeps a retry from binding values the caller changed after the call.
        var values = parameters.ToArray();
        foreach (var value in values)
        {
            if (value is CancellationToken)
            {
                throw new ArgumentException(
                    $"A CancellationToken was passed to {methodName} as a query parameter. To cancel the query, pass the parameters as a collection followed by the token: {methodName}(sql, new object?[] {{ ... }}, cancellationToken).",
                    nameof(parameters));
            }
        }

        return values;
    }

    /// <summary>
    /// Refreshes a dataset in the Spice runtime using the dataset's configured refresh settings.
    /// </summary>
    /// <param name="datasetName">The name of the dataset to refresh</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <exception cref="System.ArgumentException">Thrown when datasetName is null or empty</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task RefreshDatasetAsync(string datasetName, CancellationToken cancellationToken = default) =>
        RefreshDatasetAsync(datasetName, null, cancellationToken);

    /// <summary>
    /// Refreshes a dataset in the Spice runtime, overriding the dataset's configured
    /// refresh settings for this refresh only.
    /// </summary>
    /// <example>
    /// <code>
    /// // Refresh only the recent rows, appending them to the accelerated data.
    /// await client.RefreshDatasetAsync("taxi_trips", new RefreshOptions()
    ///     .WithRefreshSql("SELECT * FROM taxi_trips WHERE tip_amount &gt; 10.0")
    ///     .WithRefreshMode(RefreshMode.Append));
    /// </code>
    /// </example>
    /// <param name="datasetName">The name of the dataset to refresh</param>
    /// <param name="options">Overrides for this refresh, or null to use the dataset configuration</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <exception cref="System.ArgumentException">Thrown when datasetName is null or empty</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task RefreshDatasetAsync(string datasetName, RefreshOptions? options, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.RefreshDatasetAsync(datasetName, options, cancellationToken);
    }

    /// <summary>
    /// Checks whether the Spice runtime is healthy, i.e. the process is up and serving HTTP.
    /// This is the liveness signal; use <see cref="IsSpiceReadyAsync"/> to find out whether the
    /// runtime has finished loading and can serve queries.
    ///
    /// <para>
    /// A probe reports false rather than throwing when the runtime is unreachable. To bound how
    /// long it waits, pass a token from a <see cref="CancellationTokenSource"/> with a timeout.
    /// </para>
    ///
    /// <example>
    /// <code>
    /// using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    /// if (!await client.IsSpiceHealthyAsync(cts.Token))
    /// {
    ///     // The runtime is not up yet.
    /// }
    /// </code>
    /// </example>
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the probe</param>
    /// <returns>A task that resolves to true when the runtime reports healthy, false otherwise</returns>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<bool> IsSpiceHealthyAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.IsSpiceHealthyAsync(cancellationToken);
    }

    /// <summary>
    /// Checks whether the Spice runtime is ready to serve queries. The runtime reports ready once
    /// every component — datasets, accelerations, models — has finished loading, which makes this
    /// the check to gate application startup on.
    ///
    /// <para>
    /// On Spice.ai Cloud this endpoint is authenticated; configure an API key on the builder.
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the probe</param>
    /// <returns>A task that resolves to true when the runtime reports ready, false otherwise</returns>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<bool> IsSpiceReadyAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.IsSpiceReadyAsync(cancellationToken);
    }

    /// <summary>
    /// Reports the state of each of the runtime's network-facing components: <c>http</c>,
    /// <c>flight</c>, <c>metrics</c>, and <c>opentelemetry</c>, with the address each listens on.
    /// </summary>
    /// <remarks>
    /// Where <see cref="IsSpiceReadyAsync"/> answers yes or no, this says which component is not
    /// ready, and is the call to log when a client cannot connect. Unlike the probes, it throws when
    /// the runtime is unreachable.
    /// </remarks>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>One entry per component, in the order the runtime reports them</returns>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    /// <exception cref="System.Text.Json.JsonException">Thrown when the response is not a list of components</exception>
    public Task<IReadOnlyList<ConnectionDetails>> GetRuntimeStatusAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.GetRuntimeStatusAsync(cancellationToken);
    }

    /// <summary>
    /// Runs a vector, keyword, or hybrid search.
    /// </summary>
    /// <remarks>
    /// Searches datasets that have an embedding column and a loaded embedding model,
    /// returning the documents most similar to the request text. Setting
    /// <see cref="SearchRequest.Keywords"/> pre-filters the embedding column with a
    /// lexical search first, making the search hybrid.
    /// </remarks>
    /// <param name="request">The search to run</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>The matches, ordered by descending score</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when request is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when the search text is null or empty</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    public Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.SearchAsync(request, cancellationToken);
    }

    /// <summary>
    /// Lists the synchronous queries currently running on the runtime.
    /// </summary>
    /// <remarks>
    /// Synchronous queries are the ones started by <see cref="SqlAsync"/>, <see cref="SqlWithParamsAsync(string, object[])"/>,
    /// FlightSQL, NSQL, and search. The runtime does not return a query's ID to the client that
    /// submitted it, so this is how to find the ID that <see cref="CancelActiveQueryAsync"/> needs.
    ///
    /// <para>
    /// Results are scoped to the authenticated principal — an API key or a client certificate —
    /// rather than to this <see cref="SpiceClient"/> instance: every client presenting the same
    /// credential lists the same queries. Runtime releases up to and including v2.1.5 do not scope
    /// these endpoints at all; see
    /// <see href="https://github.com/spiceai/spiceai/pull/12841">spiceai/spiceai#12841</see>.
    /// </para>
    ///
    /// <para>
    /// Results also cover only the one runtime instance this client's HTTP endpoint reaches, since
    /// the runtime holds active queries in memory per process.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>The running queries, empty when none are running</returns>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    public Task<IReadOnlyList<ActiveQuery>> ListActiveQueriesAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.ListActiveQueriesAsync(cancellationToken);
    }

    /// <summary>
    /// Cancels a running synchronous query by ID.
    /// </summary>
    /// <remarks>
    /// <paramref name="queryId"/> comes from <see cref="ListActiveQueriesAsync"/>. Cancellation is
    /// scoped to the authenticated principal, not to this <see cref="SpiceClient"/> instance: any
    /// client presenting the same credential can cancel the query, while an ID outside that scope is
    /// reported as not found. This reaches the one runtime instance this client's HTTP endpoint
    /// resolves to, with the same runtime-version scoping caveat described on
    /// <see cref="ListActiveQueriesAsync"/>.
    /// </remarks>
    /// <param name="queryId">The query ID, from <see cref="ListActiveQueriesAsync"/></param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <exception cref="System.ArgumentException">Thrown when queryId is null, empty, or not a valid UUID</exception>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    public Task CancelActiveQueryAsync(string queryId, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.CancelActiveQueryAsync(queryId, cancellationToken);
    }

    /// <summary>
    /// Submits sql to the Spice runtime for asynchronous execution and returns a handle for
    /// polling status and retrieving results.
    /// </summary>
    /// <remarks>
    /// Async queries require the runtime to be running in distributed/scheduler mode; against
    /// a single-node runtime the runtime returns an error explaining that async queries are
    /// only available in cluster mode. Use <see cref="SqlAsync"/> for synchronous, streaming queries.
    /// </remarks>
    /// <example>
    /// <code>
    /// var query = await client.QueryAsync("SELECT * FROM taxi_trips");
    /// await query.WaitAsync();
    /// using var results = await query.GetResultsAsync();
    /// </code>
    /// </example>
    /// <param name="sql">SQL to run asynchronously</param>
    /// <param name="cancellationToken">Token to cancel the submission</param>
    /// <returns>A handle for polling status and retrieving results</returns>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty</exception>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<AsyncQuery> QueryAsync(string sql, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException("FlightClient not initialized");

        return FlightClient.QueryAsync(sql, null, cancellationToken);
    }

    /// <summary>
    /// Submits a parameterized query for asynchronous execution. Parameters are bound
    /// positionally ($1, $2, ...) and sent as a JSON array, so each must be a JSON-encodable value.
    /// </summary>
    /// <remarks>
    /// Async queries require the runtime to be running in distributed/scheduler mode. Use
    /// <see cref="SqlWithParamsAsync(string, object[])"/> for synchronous, streaming parameterized queries.
    /// </remarks>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values</param>
    /// <returns>A handle for polling status and retrieving results</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when parameters is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty, or a parameter is a <see cref="CancellationToken"/></exception>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    public Task<AsyncQuery> QueryWithParamsAsync(string sql, params object?[] parameters) =>
        QueryWithParamsCoreAsync(sql, CheckParameters(parameters, nameof(QueryWithParamsAsync)), CancellationToken.None);

    /// <summary>
    /// Submits a parameterized query for asynchronous execution, with a token to cancel the
    /// submission. Takes the parameters as a collection so the token can follow them.
    /// </summary>
    /// <remarks>
    /// The token cancels the submission only. To cancel a query the runtime has accepted, call
    /// <see cref="AsyncQuery.CancelAsync"/> on the returned handle.
    /// </remarks>
    /// <example>
    /// <code>
    /// var query = await client.QueryWithParamsAsync(
    ///     "SELECT * FROM taxi_trips WHERE passenger_count = $1",
    ///     new object?[] { 2 },
    ///     cancellationToken);
    /// </code>
    /// </example>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values, in placeholder order</param>
    /// <param name="cancellationToken">Token to cancel the submission</param>
    /// <returns>A handle for polling status and retrieving results</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when parameters is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty, or a parameter is a <see cref="CancellationToken"/></exception>
    /// <exception cref="System.InvalidOperationException">Thrown when the client is not initialized</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<AsyncQuery> QueryWithParamsAsync(string sql, IEnumerable<object?> parameters, CancellationToken cancellationToken = default) =>
        QueryWithParamsCoreAsync(sql, CheckParameters(parameters, nameof(QueryWithParamsAsync)), cancellationToken);

    private Task<AsyncQuery> QueryWithParamsCoreAsync(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException("FlightClient not initialized");

        object? boundParameters = parameters.Length > 0 ? parameters : null;
        return FlightClient.QueryAsync(sql, boundParameters, cancellationToken);
    }

    /// <summary>
    /// Answers a natural-language query by having the runtime's configured LLM generate SQL,
    /// then running it.
    /// </summary>
    /// <remarks>
    /// The generated SQL is returned in <see cref="NsqlResponse.Sql"/>. The runtime executes
    /// it read-only and retries generation when the query fails to run, so a thrown exception
    /// means generation or execution failed repeatedly.
    ///
    /// <para>
    /// NSQL requires an LLM model configured in the Spicepod. See
    /// https://docs.spice.ai/features/text-to-sql for how to configure one.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var result = await client.NsqlAsync(new NsqlRequest("top 5 customers by revenue"));
    /// Console.WriteLine(result.Sql);
    /// </code>
    /// </example>
    /// <param name="request">The natural-language query to answer</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>The generated SQL alongside the rows it returned</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when request is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when the query text is null or empty</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    public Task<NsqlResponse> NsqlAsync(NsqlRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.NsqlAsync(request, cancellationToken);
    }

    /// <summary>
    /// Translates a natural-language query into SQL without running it.
    /// </summary>
    /// <remarks>
    /// Use it to inspect or edit the query before running it, or to run it through
    /// <see cref="SqlAsync"/> or <see cref="SqlWithParamsAsync(string, object[])"/> so the results arrive as Arrow
    /// rather than decoded JSON.
    /// </remarks>
    /// <example>
    /// <code>
    /// var sql = await client.NsqlGenerateSqlAsync(new NsqlRequest("how many orders"));
    /// var result = await client.SqlAsync(sql);
    /// </code>
    /// </example>
    /// <param name="request">The natural-language query to translate</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>The generated SQL</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when request is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when the query text is null or empty</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the HTTP request fails</exception>
    public Task<string> NsqlGenerateSqlAsync(NsqlRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException("HttpClient not initialized");

        return HttpClient.NsqlGenerateSqlAsync(request, cancellationToken);
    }

    private bool _disposed;

    /// <summary>
    /// Releases the gRPC channel, the HTTP client and the native driver connection. Result
    /// streams the client returned are not disposed with it; dispose each one.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;

        FlightClient?.Dispose();
        AdbcClient?.Dispose();
        HttpClient?.Dispose();

        _disposed = true;
    }
}
