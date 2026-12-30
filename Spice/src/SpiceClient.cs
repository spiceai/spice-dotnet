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

/// <summary>
/// A client for a Spice runtime or Spice.ai Cloud. Create one with <see cref="SpiceClientBuilder"/>.
/// </summary>
/// <remarks>
/// A client holds a gRPC channel and an HTTP client. Create one for the lifetime of the
/// application, share it between threads, and dispose it on shutdown.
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
    /// The maximum number of retries for the steps of a query that come before its result is
    /// fetched. Defaults to 3.
    /// </summary>
    internal int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Gets or sets whether to use TLS for connections. Defaults to false for local connections.
    /// </summary>
    internal bool UseTls { get; set; }

    /// <summary>
    /// Gets or sets the path to a PEM-encoded client certificate file for mTLS.
    /// Must be used together with <see cref="TlsClientKeyFile"/>.
    /// Not supported by the .NET Standard 2.0 build of the SDK.
    /// </summary>
    internal string? TlsClientCertFile { get; set; }

    /// <summary>
    /// Gets or sets the path to a PEM-encoded client private key file for mTLS.
    /// Must be used together with <see cref="TlsClientCertFile"/>.
    /// Not supported by the .NET Standard 2.0 build of the SDK.
    /// </summary>
    internal string? TlsClientKeyFile { get; set; }

    /// <summary>
    /// Gets or sets the path to a PEM-encoded CA certificate file for server verification.
    /// When set, this CA is the only trust anchor: the system certificate store is not used, and
    /// the server's certificate must chain to this CA and be issued for the host in the address.
    /// Not supported by the .NET Standard 2.0 build of the SDK.
    /// </summary>
    internal string? TlsRootCertFile { get; set; }

    /// <summary>Whether <see cref="FlightAddress"/> was passed to the builder, as opposed to the default.</summary>
    internal bool FlightAddressSetByCaller { get; set; }

    /// <summary>Whether <see cref="HttpAddress"/> was passed to the builder, as opposed to the default.</summary>
    internal bool HttpAddressSetByCaller { get; set; }

    private SpiceFlightClient? FlightClient { get; set; }
    private SpiceHttpClient? HttpClient { get; set; }

    // Why this client makes no Flight calls, or no HTTP calls: set by Init() in place of the
    // transport when that transport's address is a default without TLS, and TLS is asked for or
    // the other address was passed with a scheme that has TLS.
    private string? _flightRefusal;
    private string? _httpRefusal;

    /// <summary>
    /// A client with the settings of this one, for <see cref="Init"/> to run on. The builder
    /// calls it on the client that holds its settings, which is never initialized.
    /// </summary>
    internal SpiceClient CopySettings() => (SpiceClient)MemberwiseClone();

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

        // An address with TLS says what the caller expects of the connection. The other address,
        // when the caller did not pass it, is the local default without TLS, and a call to it
        // would go out in plaintext, with the API key if there is one: those calls are refused
        // too. An address without TLS that the caller did pass is a choice, and is used.
        var flightDefaultBesideTls = flightHasNoTls && !FlightAddressSetByCaller && !httpHasNoTls;
        var httpDefaultBesideTls = httpHasNoTls && !HttpAddressSetByCaller && !flightHasNoTls;

        // The transports are set together, and only once both exist: a client that Build()
        // returns has both, made from the same settings, and one that fails to build has neither.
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
            else if (flightDefaultBesideTls)
            {
                flightRefusal =
                    $"The HTTP address '{HttpAddress}' uses TLS, but no Flight address was set, and the default '{FlightAddress}' does not use TLS. " +
                    "Pass a grpc+tls:// or https:// address to WithFlightAddress, or pass an address without TLS to make Flight calls without it.";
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
            else if (httpDefaultBesideTls)
            {
                httpRefusal =
                    $"The Flight address '{FlightAddress}' uses TLS, but no HTTP address was set, and the default '{HttpAddress}' does not use TLS. " +
                    "Pass an https:// address to WithHttpAddress, or pass an address without TLS to make HTTP calls without it.";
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
    /// <para>
    /// The task completes once the runtime has sent the schema of the result. The returned reader
    /// then reads one record batch from the runtime per read: the result is not buffered.
    /// </para>
    /// <para>
    /// Use <see cref="QueryAsync"/> instead to submit sql for asynchronous execution on the
    /// runtime and poll for completion, which requires the runtime to be running in
    /// distributed/scheduler mode.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// using var reader = await client.SqlAsync("SELECT * FROM taxi_trips LIMIT 10", cancellationToken);
    /// await foreach (var batch in reader.WithCancellation(cancellationToken))
    /// {
    ///     using (batch)
    ///     {
    ///         Console.WriteLine(batch.Length);
    ///     }
    /// }
    /// </code>
    /// </example>
    /// <returns>
    /// The result as a <see cref="QueryResultReader"/>: read it with <c>await foreach</c> or with
    /// <see cref="QueryResultReader.ReadNextRecordBatchAsync"/>, and dispose it when done
    /// </returns>
    /// <param name="sql">SQL to be executed against Spice</param>
    /// <param name="cancellationToken">
    /// Token to cancel the query while it is being started: asking the runtime for the result,
    /// the waits between retries, and the wait for the schema. It does not govern the returned
    /// reader. Cancel a read with the token passed to it, or end the query by disposing the reader.
    /// </param>
    /// <exception cref="System.ArgumentException">Thrown when provided sql is null or empty</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the runtime rejects the query or cannot be reached. Reading the returned stream
    /// throws it as well when the stream breaks before its end. <see cref="Spice.Errors.SpiceException.Status"/>
    /// says why.
    /// </exception>
    /// <exception cref="System.OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled, and by a read from the
    /// returned stream when the token passed to that read is cancelled
    /// </exception>
    public Task<QueryResultReader> SqlAsync(string sql, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException(_flightRefusal ?? "FlightClient not initialized");

        return FlightClient.SqlAsync(sql, cancellationToken);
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
    /// This overload takes no <see cref="CancellationToken"/>: a token cannot follow a
    /// <c>params</c> array. Use <see cref="SqlWithParamsAsync(string, IEnumerable{object}, CancellationToken)"/>
    /// to cancel the query. Use <see cref="QueryWithParamsAsync(string, object[])"/> instead to
    /// submit the parameterized query for asynchronous execution on the runtime, which requires
    /// distributed/scheduler mode.
    /// </remarks>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values (can be plain values or Param instances)</param>
    /// <returns>
    /// The result as a <see cref="QueryResultReader"/>, the type <see cref="SqlAsync"/> returns:
    /// read it with <c>await foreach</c> or with <see cref="QueryResultReader.ReadNextRecordBatchAsync"/>,
    /// and dispose it when done, which also closes the prepared statement
    /// </returns>
    /// <exception cref="System.ArgumentException">
    /// Thrown when provided sql is null or empty, when the parameter array itself is null, when a
    /// parameter has a type that cannot be bound, or when a parameter is a <see cref="CancellationToken"/>
    /// </exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the runtime rejects the query or cannot be reached. Reading the returned stream
    /// throws it as well when the stream breaks before its end. <see cref="Spice.Errors.SpiceException.Status"/>
    /// says why.
    /// </exception>
    /// <exception cref="System.OperationCanceledException">
    /// Thrown by a read from the returned stream when the token passed to that read is cancelled
    /// </exception>
    public Task<QueryResultReader> SqlWithParamsAsync(string sql, params object?[] parameters) =>
        SqlWithParamsCoreAsync(sql, parameters, CancellationToken.None);

    /// <summary>
    /// Executes a parameterized SQL query as a Flight SQL prepared statement, with a token to
    /// cancel it. Takes the parameters as a collection so that the token can follow them.
    /// </summary>
    /// <example>
    /// <code>
    /// using var result = await client.SqlWithParamsAsync(
    ///     "SELECT * FROM table WHERE id = $1 AND name = $2",
    ///     new object?[] { 123, "test" },
    ///     cancellationToken);
    /// </code>
    /// </example>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values (can be plain values or Param instances), in placeholder order</param>
    /// <param name="cancellationToken">
    /// Token to cancel the query while it is being started: creating the statement, binding its
    /// parameters, asking the runtime for the result, the waits between retries, and the wait for
    /// the schema. It does not govern the returned reader. Cancel a read with the token passed to
    /// it, or end the query by disposing the reader.
    /// </param>
    /// <returns>
    /// The result as a <see cref="QueryResultReader"/>, the type <see cref="SqlAsync"/> returns:
    /// read it with <c>await foreach</c> or with <see cref="QueryResultReader.ReadNextRecordBatchAsync"/>,
    /// and dispose it when done, which also closes the prepared statement
    /// </returns>
    /// <exception cref="System.ArgumentException">
    /// Thrown when provided sql is null or empty, when parameters is null, when a parameter has a
    /// type that cannot be bound, or when a parameter is a <see cref="CancellationToken"/>
    /// </exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the runtime rejects the query or cannot be reached. Reading the returned stream
    /// throws it as well when the stream breaks before its end. <see cref="Spice.Errors.SpiceException.Status"/>
    /// says why.
    /// </exception>
    /// <exception cref="System.OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled, and by a read from the
    /// returned stream when the token passed to that read is cancelled
    /// </exception>
    public Task<QueryResultReader> SqlWithParamsAsync(
        string sql, IEnumerable<object?> parameters, CancellationToken cancellationToken = default) =>
        SqlWithParamsCoreAsync(sql, parameters, cancellationToken);

    private Task<QueryResultReader> SqlWithParamsCoreAsync(
        string sql, IEnumerable<object?>? parameters, CancellationToken cancellationToken)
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

        var values = ToParameterArray(parameters, nameof(SqlWithParamsAsync), nameof(SqlAsync));
        var parameterBatch = values.Length > 0 ? ParameterBatch.CreateParameterBatch(values) : null;
        return FlightClient.SqlWithParamsAsync(sql, parameterBatch, cancellationToken);
    }

    /// <summary>
    /// Returns the parameters of a query as an array, and rejects a
    /// <see cref="CancellationToken"/> among them.
    /// </summary>
    /// <remarks>
    /// A token passed after the values of a <c>params</c> call binds as one more parameter: the
    /// compiler accepts it, and the query would run without the token.
    /// </remarks>
    private static object?[] ToParameterArray(
        IEnumerable<object?>? parameters, string methodName, string methodWithoutParameters)
    {
        // A bare null argument binds to the collection itself, not to one null value.
        if (parameters == null)
        {
            throw new ArgumentNullException(
                nameof(parameters),
                $"Pass a null value as (object?)null, or call {methodWithoutParameters} for a query without parameters.");
        }

        var values = parameters as object?[] ?? parameters.ToArray();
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
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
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
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task RefreshDatasetAsync(string datasetName, RefreshOptions? options, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (HttpClient == null) throw new InvalidOperationException(_httpRefusal ?? "HttpClient not initialized");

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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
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
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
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
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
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
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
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
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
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
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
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
    /// positionally ($1, $2, ...) and sent as a JSON array, so each must be a value JSON writes as a
    /// string, a number, a boolean or null. A <see cref="Param"/> is sent as the value it holds.
    /// </summary>
    /// <remarks>
    /// Async queries require the runtime to be running in distributed/scheduler mode. Use
    /// <see cref="SqlWithParamsAsync(string, object[])"/> for synchronous, streaming parameterized
    /// queries. This overload takes no <see cref="CancellationToken"/>: a token cannot follow a
    /// <c>params</c> array. Use <see cref="QueryWithParamsAsync(string, IEnumerable{object}, CancellationToken)"/>
    /// to cancel the submission.
    /// </remarks>
    /// <param name="sql">SQL query with positional parameter placeholders ($1, $2, etc.)</param>
    /// <param name="parameters">The parameter values</param>
    /// <returns>A handle for polling status and retrieving results</returns>
    /// <exception cref="System.ArgumentException">
    /// Thrown when provided sql is null or empty, when the parameter array itself is null, when a
    /// parameter is a <see cref="CancellationToken"/>, or when a parameter cannot be written as a
    /// JSON string, number, boolean or null
    /// </exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">Thrown when the runtime rejects the query or cannot be reached</exception>
    public Task<AsyncQuery> QueryWithParamsAsync(string sql, params object?[] parameters) =>
        QueryWithParamsCoreAsync(sql, parameters, CancellationToken.None);

    /// <summary>
    /// Submits a parameterized query for asynchronous execution, with a token to cancel the
    /// submission. Takes the parameters as a collection so that the token can follow them.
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
    /// <exception cref="System.ArgumentException">
    /// Thrown when provided sql is null or empty, when parameters is null, when a parameter is
    /// a <see cref="CancellationToken"/>, or when a parameter cannot be written as a JSON string,
    /// number, boolean or null
    /// </exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the address this call uses was not set, and TLS is asked for or the other address
    /// uses TLS: the default has no TLS
    /// </exception>
    /// <exception cref="Spice.Errors.SpiceException">Thrown when the runtime rejects the query or cannot be reached</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<AsyncQuery> QueryWithParamsAsync(
        string sql, IEnumerable<object?> parameters, CancellationToken cancellationToken = default) =>
        QueryWithParamsCoreAsync(sql, parameters, cancellationToken);

    private Task<AsyncQuery> QueryWithParamsCoreAsync(
        string sql, IEnumerable<object?>? parameters, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        if (FlightClient == null) throw new InvalidOperationException(_flightRefusal ?? "FlightClient not initialized");

        var values = ToParameterArray(parameters, nameof(QueryWithParamsAsync), nameof(QueryAsync));
        object? boundParameters = values.Length > 0 ? AsyncQueryParameters.Encode(values, nameof(parameters)) : null;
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
    /// Releases the gRPC channel and the HTTP client. A result the client returned is not
    /// disposed with it: dispose each one.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;

        FlightClient?.Dispose();
        HttpClient?.Dispose();

        _disposed = true;
    }
}