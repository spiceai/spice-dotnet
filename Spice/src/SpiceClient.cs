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
using Spice.Config;
using Spice.Datasets;
using Spice.Flight;
using Spice.Http;
using Spice.Nsql;
using Spice.Params;
using Spice.Query;
using Spice.Search;
using Spice.Status;

namespace Spice;

public class SpiceClient : IDisposable
{
    /// <summary>
    /// Gets or sets the application ID. This property is internal set and can be null.
    /// </summary>
    public string? AppId { get; internal set; }

    /// <summary>
    /// Gets or sets the API key. This property is internal set and can be null.
    /// </summary>
    public string? ApiKey { get; internal set; }

    /// <summary>
    /// Gets or sets the User-Agent string. This property is internal set and can be null.
    /// </summary>
    public string? UserAgent { get; internal set; }

    /// <summary>
    /// Gets or sets the flight address. This property is internal set and defaults to local flight endpoint.
    /// </summary>
    public string FlightAddress { get; internal set; } = SpiceDefaultConfigLocal.FlightAddress;

    /// <summary>
    /// Gets or sets the HTTP address. This property is internal set and defaults to local HTTP endpoint.
    /// </summary>
    public string HttpAddress { get; internal set; } = SpiceDefaultConfigLocal.HttpAddress;

    /// <summary>
    /// Gets or sets the maximum number of retries. This property is internal set and defaults to 3.
    /// </summary>
    public int MaxRetries { get; internal set; } = 3;

    /// <summary>
    /// Gets or sets whether to use TLS for connections. This property is internal set and defaults to false for local connections.
    /// </summary>
    public bool UseTls { get; internal set; }

    /// <summary>
    /// Gets or sets the path to a PEM-encoded client certificate file for mTLS.
    /// Must be used together with <see cref="TlsClientKeyFile"/>.
    /// Not supported by the .NET Standard 2.0 build of the SDK.
    /// </summary>
    public string? TlsClientCertFile { get; internal set; }

    /// <summary>
    /// Gets or sets the path to a PEM-encoded client private key file for mTLS.
    /// Must be used together with <see cref="TlsClientCertFile"/>.
    /// Not supported by the .NET Standard 2.0 build of the SDK.
    /// </summary>
    public string? TlsClientKeyFile { get; internal set; }

    /// <summary>
    /// Gets or sets the path to a PEM-encoded CA certificate file for server verification.
    /// When set, this CA is the only trust anchor: the system certificate store is not used, and
    /// the server's certificate must chain to this CA and be issued for the host in the address.
    /// Not supported by the .NET Standard 2.0 build of the SDK.
    /// </summary>
    public string? TlsRootCertFile { get; internal set; }

    /// <summary>Whether <see cref="FlightAddress"/> was passed to the builder, as opposed to the default.</summary>
    internal bool FlightAddressSetByCaller { get; set; }

    /// <summary>Whether <see cref="HttpAddress"/> was passed to the builder, as opposed to the default.</summary>
    internal bool HttpAddressSetByCaller { get; set; }

    private SpiceFlightClient? FlightClient { get; set; }
    private SpiceHttpClient? HttpClient { get; set; }

    // Why this client makes no Flight calls, or no HTTP calls: set by Init() in place of the
    // transport when TLS is asked for and that transport's address is a default without TLS.
    private string? _flightRefusal;
    private string? _httpRefusal;


    internal void Init()
    {
#if !NET8_0_OR_GREATER
        // This build has no code that applies custom certificates to a connection. A client
        // built without them would connect in a way the caller did not ask for, so refuse.
        if (TlsRootCertFile != null || TlsClientCertFile != null || TlsClientKeyFile != null)
        {
            throw new NotSupportedException(
                "The .NET Standard 2.0 build of the Spice SDK cannot apply a custom TLS root certificate or a TLS " +
                "client certificate. Target net10.0 or later to use WithTlsRootCertificate and " +
                "WithTlsClientCertificate, or remove the setting to verify the server against the system trust store.");
        }
#endif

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

        // The caller asked for TLS. An address without TLS would be connected to without it,
        // and without the certificates the caller configured. One the caller passed contradicts
        // the TLS setting, and the client is refused. One the caller did not pass is the local
        // default: the client is built, for the calls to the other address, and the calls that
        // would go to the default are refused.
        var tlsAskedFor = UseTls || TlsRootCertFile != null || hasCert || hasKey;
        var flightHasNoTls = !schemeRequiresTls;
        // Only an https address has TLS. The scheme is read the way the HTTP client reads it,
        // which takes a backslash in an http address for a slash: "http:\\host" is plain http.
        var httpHasNoTls = !(Uri.TryCreate(HttpAddress.Trim(), UriKind.Absolute, out var httpUri)
                             && httpUri.Scheme == Uri.UriSchemeHttps);
        if (tlsAskedFor && flightHasNoTls && FlightAddressSetByCaller)
        {
            throw new InvalidOperationException(
                $"TLS is asked for, but the Flight address '{FlightAddress}' does not use TLS. " +
                "Use grpc+tls:// or https://, or remove the TLS settings.");
        }

        if (tlsAskedFor && httpHasNoTls && HttpAddressSetByCaller)
        {
            throw new InvalidOperationException(
                $"TLS is asked for, but the HTTP address '{HttpAddress}' does not use TLS. " +
                "Use https://, or remove the TLS settings.");
        }

        // Build() may run again on the builder that made this client, and it configures this
        // same client. The transports are replaced together, and only once both exist, so that
        // no later call can use one that was made from settings the caller has since changed.
        SpiceFlightClient? flightClient = null;
        SpiceHttpClient? httpClient = null;
        string? flightRefusal = null;
        string? httpRefusal = null;
        try
        {
            if (tlsAskedFor && flightHasNoTls)
            {
                flightRefusal =
                    $"TLS is asked for, but no Flight address was set, and the default '{FlightAddress}' does not use TLS. " +
                    "Pass a grpc+tls:// or https:// address to WithFlightAddress, or remove the TLS settings.";
            }
            else
            {
                flightClient = new SpiceFlightClient(flightAddress, MaxRetries, AppId, ApiKey, UserAgent, useTls, TlsClientCertFile, TlsClientKeyFile, TlsRootCertFile, bearerAuth);
            }

            if (tlsAskedFor && httpHasNoTls)
            {
                // Creating the transport reads the certificate files, so that a file that cannot be
                // read fails here, as it does for a client that uses the address.
                new SpiceHttpClient(HttpAddress, ApiKey, UserAgent, TlsClientCertFile, TlsClientKeyFile, TlsRootCertFile).Dispose();
                httpRefusal =
                    $"TLS is asked for, but no HTTP address was set, and the default '{HttpAddress}' does not use TLS. " +
                    "Pass an https:// address to WithHttpAddress, or remove the TLS settings.";
            }
            else
            {
                httpClient = new SpiceHttpClient(HttpAddress, ApiKey, UserAgent, TlsClientCertFile, TlsClientKeyFile, TlsRootCertFile);
            }
        }
        catch
        {
            flightClient?.Dispose();
            throw;
        }

        // The transports of an earlier Build() are let go, not disposed: a call that another
        // thread started on one of them before this Build() still runs to its end.
        FlightClient = flightClient;
        HttpClient = httpClient;
        _flightRefusal = flightRefusal;
        _httpRefusal = httpRefusal;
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
    /// Use <see cref="QueryAsync"/> instead to submit sql for asynchronous execution on the
    /// runtime and poll for completion, which requires the runtime to be running in
    /// distributed/scheduler mode.
    /// </remarks>
    /// <returns>
    /// The result as a <see cref="QueryResultReader"/>: read it with <c>await foreach</c> or with
    /// <see cref="QueryResultReader.ReadNextRecordBatchAsync"/>, and dispose it when done
    /// </returns>
    /// <param name="sql">SQL to be executed against Spice</param>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the runtime rejects the query or cannot be reached. Reading the returned stream
    /// throws it as well when the stream breaks before its end. <see cref="Spice.Errors.SpiceException.Status"/>
    /// says why.
    /// </exception>
    /// <exception cref="System.OperationCanceledException">
    /// Thrown by a read from the returned stream when the token passed to that read is cancelled
    /// </exception>
    public Task<QueryResultReader> SqlAsync(string sql)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException(_flightRefusal ?? "FlightClient not initialized");

        return FlightClient.SqlAsync(sql);
    }

    /// <summary>
    /// Executes a parameterized SQL query as a Flight SQL prepared statement and streams the results back.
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
    /// var result = await client.SqlWithParamsAsync(
    ///     "SELECT * FROM table WHERE id = $1 AND name = $2",
    ///     123, "test");
    ///
    /// // With explicit types
    /// var result = await client.SqlWithParamsAsync(
    ///     "SELECT * FROM table WHERE id = $1 AND amount = $2",
    ///     Param.Int32(123), Param.Double(99.99));
    /// </code>
    /// </example>
    /// </summary>
    /// <remarks>
    /// Use <see cref="QueryWithParamsAsync"/> instead to submit the parameterized query for
    /// asynchronous execution on the runtime, which requires distributed/scheduler mode.
    /// </remarks>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values (can be plain values or Param instances)</param>
    /// <returns>
    /// The result as a <see cref="QueryResultReader"/>, the type <see cref="SqlAsync"/> returns:
    /// read it with <c>await foreach</c> or with <see cref="QueryResultReader.ReadNextRecordBatchAsync"/>,
    /// and dispose it when done, which also closes the prepared statement
    /// </returns>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty, when the parameter array itself is null, or when a parameter has a type that cannot be bound</exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the runtime rejects the query or cannot be reached. Reading the returned stream
    /// throws it as well when the stream breaks before its end. <see cref="Spice.Errors.SpiceException.Status"/>
    /// says why.
    /// </exception>
    /// <exception cref="System.OperationCanceledException">
    /// Thrown by a read from the returned stream when the token passed to that read is cancelled
    /// </exception>
    public Task<QueryResultReader> SqlWithParamsAsync(string sql, params object?[] parameters)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException(_flightRefusal ?? "FlightClient not initialized");
        if (string.IsNullOrEmpty(sql))
        {
            throw new ArgumentException("No SQL provided", nameof(sql));
        }

        // A bare null argument binds to the array itself, not to one null value.
        if (parameters == null)
        {
            throw new ArgumentNullException(
                nameof(parameters), "Pass a null value as (object?)null, or call SqlAsync for a query without parameters.");
        }

        var parameterBatch = parameters.Length > 0 ? ParameterBatch.CreateParameterBatch(parameters) : null;
        return FlightClient.SqlWithParamsAsync(sql, parameterBatch);
    }

    /// <summary>
    /// Refreshes a dataset in the Spice runtime using the dataset's configured refresh settings.
    /// </summary>
    /// <param name="datasetName">The name of the dataset to refresh</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <exception cref="System.ArgumentException">Thrown when datasetName is null or empty</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    public Task RefreshDatasetAsync(string datasetName) => RefreshDatasetAsync(datasetName, null);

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
    /// <returns>A task representing the asynchronous operation</returns>
    /// <exception cref="System.ArgumentException">Thrown when datasetName is null or empty</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    public Task RefreshDatasetAsync(string datasetName, RefreshOptions? options)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

        return HttpClient.RefreshDatasetAsync(datasetName, options);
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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<bool> IsSpiceHealthyAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<bool> IsSpiceReadyAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<IReadOnlyList<ConnectionDetails>> GetRuntimeStatusAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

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
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

        return HttpClient.SearchAsync(request, cancellationToken);
    }

    /// <summary>
    /// Lists the synchronous queries currently running on the runtime.
    /// </summary>
    /// <remarks>
    /// Synchronous queries are the ones started by <see cref="SqlAsync"/>, <see cref="SqlWithParamsAsync"/>,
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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<IReadOnlyList<ActiveQuery>> ListActiveQueriesAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task CancelActiveQueryAsync(string queryId, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">Thrown when the runtime rejects the query or cannot be reached</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<AsyncQuery> QueryAsync(string sql, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException(_flightRefusal ?? "FlightClient not initialized");

        return FlightClient.QueryAsync(sql, null, cancellationToken);
    }

    /// <summary>
    /// Submits a parameterized query for asynchronous execution. Parameters are bound
    /// positionally ($1, $2, ...) and sent as a JSON array, so each must be a JSON-encodable value.
    /// </summary>
    /// <remarks>
    /// Async queries require the runtime to be running in distributed/scheduler mode. Use
    /// <see cref="SqlWithParamsAsync"/> for synchronous, streaming parameterized queries.
    /// </remarks>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values</param>
    /// <returns>A handle for polling status and retrieving results</returns>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty, or when the parameter array itself is null</exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when TLS is asked for and the address this call uses was not set: its default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">Thrown when the runtime rejects the query or cannot be reached</exception>
    public Task<AsyncQuery> QueryWithParamsAsync(string sql, params object?[] parameters)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException(_flightRefusal ?? "FlightClient not initialized");

        // A bare null argument binds to the array itself, not to one null value.
        if (parameters == null)
        {
            throw new ArgumentNullException(
                nameof(parameters), "Pass a null value as (object?)null, or call QueryAsync for a query without parameters.");
        }

        object? boundParameters = parameters.Length > 0 ? parameters : null;
        return FlightClient.QueryAsync(sql, boundParameters, CancellationToken.None);
    }

    /// <summary>
    /// Answers a natural-language query by having the runtime's configured LLM generate SQL,
    /// then running it.
    /// </summary>
    /// <remarks>
    /// The generated SQL is returned in <see cref="NsqlResponse.SQL"/>. The runtime executes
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
    /// Console.WriteLine(result.SQL);
    /// </code>
    /// </example>
    /// <param name="request">The natural-language query to answer</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>The generated SQL alongside the rows it returned</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when request is null</exception>
    /// <exception cref="System.ArgumentException">Thrown when the query text is null or empty</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<NsqlResponse> NsqlAsync(NsqlRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

        return HttpClient.NsqlAsync(request, cancellationToken);
    }

    /// <summary>
    /// Translates a natural-language query into SQL without running it.
    /// </summary>
    /// <remarks>
    /// Use it to inspect or edit the query before running it, or to run it through
    /// <see cref="SqlAsync"/> or <see cref="SqlWithParamsAsync"/> so the results arrive as Arrow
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
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<string> NsqlGenerateSqlAsync(NsqlRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

        return HttpClient.NsqlGenerateSqlAsync(request, cancellationToken);
    }

    private bool _disposed;

    /// <summary>
    /// Releases all resources used by the <see cref="SpiceClient"/>.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the unmanaged resources used by the <see cref="SpiceClient"/> and optionally releases the managed resources.
    /// </summary>
    /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            FlightClient?.Dispose();
            HttpClient?.Dispose();
        }

        _disposed = true;
    }
}