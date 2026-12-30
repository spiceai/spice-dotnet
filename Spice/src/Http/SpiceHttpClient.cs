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
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Spice.Common;
using Spice.Datasets;
using Spice.Errors;
using Spice.Nsql;
using Spice.Query;
using Spice.Search;
using Spice.Status;

namespace Spice.Http;

/// <summary>
/// HTTP client for Spice runtime operations.
/// </summary>
internal class SpiceHttpClient : ISpiceHttpClient
{
    private readonly HttpClient _httpClient;
    private readonly string _httpAddress;
    private bool _disposed;

    /// <summary>
    /// Creates the HTTP client.
    /// </summary>
    /// <remarks>
    /// The API key goes out as <c>X-API-Key</c> on every request, for plain keys and Spice Cloud
    /// keys (<c>appId|secret</c>) alike. Spice runtimes and the Spice Cloud data plane accept only
    /// <c>X-API-Key</c> or <c>Authorization: Bearer</c> on HTTP; Basic auth is used only for the
    /// Flight handshake with a Cloud key.
    /// </remarks>
    internal SpiceHttpClient(string httpAddress, string? apiKey, string? userAgent,
        string? tlsClientCertFile = null, string? tlsClientKeyFile = null, string? tlsRootCertFile = null)
    {
        var sendsApiKey = !string.IsNullOrEmpty(apiKey);
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(httpAddress);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(httpAddress, nameof(httpAddress));
#endif

        _httpAddress = httpAddress.Trim().TrimEnd('/');

#if NET8_0_OR_GREATER
        if (tlsClientCertFile != null || tlsRootCertFile != null)
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                // X-API-Key, unlike Authorization, survives redirects; don't forward it to another origin.
                AllowAutoRedirect = !sendsApiKey,
            };
            if (tlsClientCertFile != null && tlsClientKeyFile != null)
            {
                var clientCert = ClientCertificateLoader.LoadForClientAuth(tlsClientCertFile, tlsClientKeyFile);
                handler.SslOptions.ClientCertificates =
                    new System.Security.Cryptography.X509Certificates.X509Certificate2Collection { clientCert };
            }
            if (tlsRootCertFile != null)
            {
#pragma warning disable SYSLIB0057
                var caCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(tlsRootCertFile);
#pragma warning restore SYSLIB0057
                handler.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
                    CustomRootCertificateValidator.Validate(caCert, cert, chain, errors);
            }
            _httpClient = new HttpClient(handler);
        }
        else
#endif
        {
            // X-API-Key, unlike Authorization, survives redirects; don't forward it to another origin.
            _httpClient = sendsApiKey
                ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                : new HttpClient();
        }

        ApplyDefaultHeaders(_httpClient, apiKey, userAgent);
    }

    /// <summary>
    /// Creates the HTTP client over a caller-supplied handler. Used by tests to observe the
    /// requests the client sends.
    /// </summary>
    internal SpiceHttpClient(string httpAddress, string? apiKey, string? userAgent, HttpMessageHandler handler)
    {
        _httpAddress = httpAddress.Trim().TrimEnd('/');
        _httpClient = new HttpClient(handler);
        ApplyDefaultHeaders(_httpClient, apiKey, userAgent);
    }

    private static void ApplyDefaultHeaders(HttpClient httpClient, string? apiKey, string? userAgent)
    {
        if (!string.IsNullOrEmpty(apiKey))
        {
            // The full key, including the "appId|" prefix of a Spice Cloud key.
            httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        }

        // Sent as it is, as on Flight calls: Add would refuse a value that is not a list of products and comments.
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgentHelper.BuildUserAgent(userAgent));
    }

    /// <summary>
    /// Refreshes a dataset in the Spice runtime.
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
    /// <param name="datasetName">The name of the dataset to refresh</param>
    /// <param name="options">Overrides for this refresh, or null to use the dataset configuration</param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <remarks>
    /// The name is sent as one escaped path segment, so it always names the dataset it spells.
    /// </remarks>
    /// <exception cref="System.ArgumentException">Thrown when datasetName is null or empty, is "." or "..",
    /// contains '/', '\' or '%', or is not valid UTF-16 (a name that could reach another route)</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public async Task RefreshDatasetAsync(string datasetName, RefreshOptions? options, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetName);
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
        ThrowHelper.ThrowIfNullOrWhiteSpace(datasetName, nameof(datasetName));
#endif

        var url = $"{_httpAddress}/v1/datasets/{DatasetPathSegment(datasetName)}/acceleration/refresh";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(options?.ToJson() ?? "{}", Encoding.UTF8, "application/json"),
        };
        var (status, body) = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!IsSuccess(status))
        {
            throw TransportErrors.FromHttpStatus(
                status,
                $"Refreshing dataset \"{datasetName}\" failed with status {(int)status} ({status}): {ExtractErrorMessage(body)}");
        }
    }

    /// <summary>
    /// Escapes a dataset name as a single URL path segment.
    /// </summary>
    /// <remarks>
    /// The name is caller input that reaches the runtime inside the request path. Formatted in
    /// as-is, '/', '?' and '#' change the route and ".." is resolved away, so
    /// "orders/acceleration/refresh#" refreshed orders and returned normally. '/' and '\' are
    /// rejected rather than escaped because a proxy that decodes the path before routing turns
    /// %2F back into a separator, and '%' is rejected so a second decode cannot produce one.
    /// Matches spice-java's refreshDataset.
    /// </remarks>
    internal static string DatasetPathSegment(string datasetName)
    {
        if (datasetName == "." || datasetName == ".." || datasetName.IndexOfAny(DatasetNameSeparators) >= 0)
        {
            throw new ArgumentException(
                $"Dataset name \"{datasetName}\" cannot be sent in a request path: it is \".\" or \"..\", or contains '/', '\\' or '%'.",
                nameof(datasetName));
        }

        for (var i = 0; i < datasetName.Length; i++)
        {
            if (char.IsHighSurrogate(datasetName[i]) && i + 1 < datasetName.Length && char.IsLowSurrogate(datasetName[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(datasetName[i]))
            {
                throw new ArgumentException(
                    $"Dataset name contains an unpaired surrogate at index {i}; it is not valid UTF-16.",
                    nameof(datasetName));
            }
        }

        return Uri.EscapeDataString(datasetName);
    }

    private static readonly char[] DatasetNameSeparators = { '/', '\\', '%' };

    /// <summary>
    /// Checks whether the Spice runtime is healthy by calling the <c>/health</c> endpoint.
    /// The endpoint is unauthenticated and returns 200 with a body of "ok" when the runtime is up.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the probe</param>
    /// <returns>A task that resolves to true when the runtime reports healthy, false otherwise</returns>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<bool> IsSpiceHealthyAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
#endif
        return ProbeAsync($"{_httpAddress}/health", "ok", cancellationToken);
    }

    /// <summary>
    /// Checks whether the Spice runtime is ready to serve queries by calling the <c>/v1/ready</c> endpoint.
    /// The runtime returns 200 with a body of "ready" once every component has loaded, and 503 until then.
    /// On Spice.ai Cloud this endpoint is authenticated and requires an API key on the client.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the probe</param>
    /// <returns>A task that resolves to true when the runtime reports ready, false otherwise</returns>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public Task<bool> IsSpiceReadyAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
#endif
        return ProbeAsync($"{_httpAddress}/v1/ready", "ready", cancellationToken);
    }

    /// <summary>
    /// Issues a probe request and reports whether the runtime returned success with the expected body.
    /// A probe never surfaces a transport failure as an exception — an unreachable or unhealthy runtime
    /// is a false result, which is the state the caller is asking about. Cancellation requested by the
    /// caller is propagated, so a probe can participate in a wider timeout.
    /// </summary>
    /// <param name="url">Absolute URL of the endpoint to probe</param>
    /// <param name="expectedBody">Body the runtime returns when the probe passes, compared case-insensitively</param>
    /// <param name="cancellationToken">Token used to cancel the probe</param>
    private async Task<bool> ProbeAsync(string url, string expectedBody, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

#if NET8_0_OR_GREATER
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
#else
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#endif
            // Match the body exactly rather than by substring: /v1/ready answers "not ready"
            // when the runtime is still loading, which contains the success token.
            return string.Equals(body.Trim(), expectedBody, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // The request timed out rather than being cancelled by the caller.
            return false;
        }
        catch (HttpRequestException)
        {
            // The runtime is unreachable, which is the answer the probe is looking for.
            return false;
        }
    }

    /// <summary>
    /// Reports the state of each of the runtime's network-facing components, by calling
    /// <c>GET /v1/status</c>.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>One entry per component, in the order the runtime reports them</returns>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public async Task<IReadOnlyList<ConnectionDetails>> GetRuntimeStatusAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
#endif

        var url = $"{_httpAddress}/v1/status";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var (status, body) = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (status == HttpStatusCode.Forbidden)
        {
            throw TransportErrors.FromHttpStatus(
                status,
                "Reading runtime status failed: the configured API key does not allow reading runtime status, use a key with read access.");
        }
        if (!IsSuccess(status))
        {
            throw TransportErrors.FromHttpStatus(
                status, $"GET {url} failed with status {(int)status} ({status}): {ExtractErrorMessage(body)}");
        }

        return ReadJson("GET /v1/status", () => ParseRuntimeStatus(body));
    }

    /// <summary>
    /// Reads the <c>/v1/status</c> body: a JSON array of <c>{name, endpoint, status}</c> objects.
    /// </summary>
    /// <remarks>
    /// Anything else is rejected rather than coerced. An empty list would read as a runtime with no
    /// components, and a missing field would surface later as an empty string the caller cannot tell
    /// from a real value. Extra fields are ignored, so a newer runtime that adds one still parses.
    /// </remarks>
    internal static IReadOnlyList<ConnectionDetails> ParseRuntimeStatus(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException(
                $"Expected a JSON array of components from /v1/status, received {DescribeKind(root.ValueKind)}.");
        }

        var connections = new List<ConnectionDetails>();
        var index = 0;
        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException(
                    $"Malformed component in /v1/status response: entry {index} is {DescribeKind(entry.ValueKind)}, not an object.");
            }

            var status = RequireString(entry, "status", index);
            connections.Add(new ConnectionDetails
            {
                Name = RequireString(entry, "name", index),
                Endpoint = RequireString(entry, "endpoint", index),
                Status = ParseComponentStatus(status),
                StatusText = status,
            });
            index++;
        }

        return connections;
    }

    private static string RequireString(JsonElement entry, string property, int index)
    {
        if (!entry.TryGetProperty(property, out var value))
        {
            throw new JsonException(
                $"Malformed component in /v1/status response: entry {index} has no \"{property}\".");
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException(
                $"Malformed component in /v1/status response: entry {index} has a \"{property}\" that is {DescribeKind(value.ValueKind)}, not a string.");
        }

        return value.GetString()!;
    }

    /// <summary>
    /// Maps the runtime's status string onto <see cref="ComponentStatus"/>, case-insensitively.
    /// Matched by name rather than with <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/>,
    /// which would also accept numbers and comma-separated flag lists.
    /// </summary>
    internal static ComponentStatus ParseComponentStatus(string status) => status.ToLowerInvariant() switch
    {
        "initializing" => ComponentStatus.Initializing,
        "ready" => ComponentStatus.Ready,
        "disabled" => ComponentStatus.Disabled,
        "error" => ComponentStatus.Error,
        "refreshing" => ComponentStatus.Refreshing,
        "shuttingdown" => ComponentStatus.ShuttingDown,
        "notloaded" => ComponentStatus.NotLoaded,
        _ => ComponentStatus.Unknown,
    };

    private static string DescribeKind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Null => "null",
        _ => kind.ToString(),
    };

    /// <summary>
    /// Options used to serialize search requests and deserialize search responses.
    /// </summary>
    private static readonly JsonSerializerOptions SearchJsonOptions = new()
    {
        PropertyNamingPolicy = null,
    };

    /// <summary>
    /// Runs a vector, keyword, or hybrid search against datasets with an embedding column.
    /// </summary>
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
    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text, $"{nameof(request)}.{nameof(request.Text)}");
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
        ThrowHelper.ThrowIfNull(request, nameof(request));
        ThrowHelper.ThrowIfNullOrWhiteSpace(request.Text, $"{nameof(request)}.{nameof(request.Text)}");
#endif

        var url = $"{_httpAddress}/v1/search";
        var json = JsonSerializer.Serialize(request, SearchJsonOptions);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        var (status, body) = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);

        if (!IsSuccess(status))
        {
            // Surface the runtime's own message — it names what the caller needs to fix.
            throw TransportErrors.FromHttpStatus(
                status, $"Search failed with status {(int)status}: {ExtractErrorMessage(body)}");
        }

        return ReadJson("POST /v1/search", () => ParseSearchResponse(body));
    }

    /// <summary>
    /// Reads the <c>/v1/search</c> body: <c>{results, duration_ms}</c>, each result carrying at
    /// least <c>dataset</c> and <c>_score</c>.
    /// </summary>
    /// <remarks>
    /// The runtime always writes those fields, so a body without them (an empty object, an error
    /// envelope from a proxy) is rejected rather than read as a search that found nothing.
    /// <c>score</c> is the name older runtimes gave <c>_score</c>. The maps of a match may be left
    /// out, as the runtime does with an empty one, but not be anything other than an object.
    /// Extra fields are ignored.
    /// </remarks>
    internal static SearchResponse ParseSearchResponse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException(
                $"Expected a search response from /v1/search, received {DescribeKind(root.ValueKind)}, not an object.");
        }

        var results = RequireSearchField(root, "results", JsonValueKind.Array, "The /v1/search response");
        RequireSearchField(root, "duration_ms", JsonValueKind.Number, "The /v1/search response");

        var scores = new List<double?>();
        var index = 0;
        foreach (var entry in results.EnumerateArray())
        {
            var where = $"Malformed /v1/search response: result {index}";
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException($"{where} is {DescribeKind(entry.ValueKind)}, not an object.");
            }

            RequireSearchField(entry, "dataset", JsonValueKind.String, where);
            if (!entry.TryGetProperty("_score", out _) && entry.TryGetProperty("score", out _))
            {
                var legacy = RequireSearchField(entry, "score", JsonValueKind.Number, where);
                if (!legacy.TryGetDouble(out var score))
                {
                    throw new JsonException($"{where} has a \"score\" that is not a 64-bit number.");
                }
                scores.Add(score);
            }
            else
            {
                RequireSearchField(entry, "_score", JsonValueKind.Number, where);
                scores.Add(null);
            }

            foreach (var map in SearchMatchMaps)
            {
                if (entry.TryGetProperty(map, out _))
                {
                    RequireSearchField(entry, map, JsonValueKind.Object, where);
                }
            }
            index++;
        }

        var response = root.Deserialize<SearchResponse>(SearchJsonOptions)!;
        for (var i = 0; i < scores.Count; i++)
        {
            if (scores[i] is { } score)
            {
                response.Results[i].Score = score;
            }
        }

        return response;
    }

    private static readonly string[] SearchMatchMaps = { "matches", "primary_key", "data", "metadata" };

    private static JsonElement RequireSearchField(
        JsonElement parent, string property, JsonValueKind kind, string where)
    {
        if (!parent.TryGetProperty(property, out var value))
        {
            throw new JsonException($"{where} has no \"{property}\".");
        }
        if (value.ValueKind != kind)
        {
            throw new JsonException(
                $"{where} has a \"{property}\" that is {DescribeKind(value.ValueKind)}, not {DescribeKind(kind)}.");
        }

        return value;
    }

    /// <summary>
    /// Lists the synchronous queries currently running, by calling <c>GET /v1/sql/active</c>.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>The running queries, empty when none are running</returns>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public async Task<IReadOnlyList<ActiveQuery>> ListActiveQueriesAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
#endif

        var url = $"{_httpAddress}/v1/sql/active";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var (status, body) = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (status == HttpStatusCode.Forbidden)
        {
            throw TransportErrors.FromHttpStatus(
                status,
                "Listing active queries failed: the configured API key does not allow listing queries, use a key with write access.");
        }
        if (!IsSuccess(status))
        {
            throw TransportErrors.FromHttpStatus(
                status, $"GET {url} failed with status {(int)status} ({status}): {ExtractErrorMessage(body)}");
        }

        var decoded = ReadJson("GET /v1/sql/active", () => JsonSerializer.Deserialize<ActiveQueriesResponse>(body));
        return decoded?.Queries ?? new List<ActiveQuery>();
    }

    /// <summary>
    /// Cancels a running synchronous query by ID, by calling <c>POST /v1/sql/{id}/cancel</c>.
    /// </summary>
    /// <param name="queryId">The query ID, from <see cref="ListActiveQueriesAsync"/></param>
    /// <param name="cancellationToken">Token to cancel the request</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <exception cref="System.ArgumentException">Thrown when queryId is null, empty, or not a valid UUID</exception>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when the request fails: the runtime cannot be reached, does not answer in time, or
    /// answers with an error or with something the SDK cannot read.
    /// <see cref="Spice.Errors.SpiceException.Status"/> says why
    /// </exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    public async Task CancelActiveQueryAsync(string queryId, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
        ThrowHelper.ThrowIfNullOrWhiteSpace(queryId, nameof(queryId));
#endif

        // queryId is caller input that reaches the runtime as a URL path segment. Reject
        // anything that is not a canonical UUID here, rather than building a path from it:
        // a value like "." or ".." is unreserved and survives escaping, so a proxy or server
        // that resolves dot segments could route this POST somewhere the caller never named.
        if (!IsValidQueryId(queryId))
        {
            throw new ArgumentException(
                $"Query ID \"{queryId}\" is not a valid UUID. Use the QueryId from {nameof(ListActiveQueriesAsync)}.",
                nameof(queryId));
        }

        var url = $"{_httpAddress}/v1/sql/{Uri.EscapeDataString(queryId)}/cancel";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        var (status, body) = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (IsSuccess(status))
        {
            return;
        }

        throw TransportErrors.FromHttpStatus(status, status switch
        {
            // The SDK checks the shape of the ID before it sends it, so this is the runtime's verdict.
            HttpStatusCode.BadRequest =>
                $"The runtime did not accept query ID \"{queryId}\": it is not a valid UUID. Use the QueryId from {nameof(ListActiveQueriesAsync)}.",
            HttpStatusCode.Forbidden =>
                "Cancelling the query failed: the configured API key does not allow cancelling queries, use a key with write access.",
            HttpStatusCode.NotFound =>
                $"No active query \"{queryId}\" found: it may have already finished, or it was submitted under a different API key.",
            _ => $"POST {url} failed with status {(int)status} ({status}): {ExtractErrorMessage(body)}",
        });
    }

    /// <summary>
    /// Reports whether queryId has the exact canonical hyphenated shape the runtime parses
    /// as a UUID (36 characters, lowercase or uppercase hex, no surrounding whitespace or
    /// braces) — the IDs this SDK cancels always come from <see cref="ListActiveQueriesAsync"/>,
    /// so anything looser cannot name a running query.
    /// </summary>
    private static bool IsValidQueryId(string queryId) =>
        queryId.Length == 36 && Guid.TryParseExact(queryId, "D", out _);

    /// <summary>
    /// Asks the runtime for the envelope carrying the generated SQL alongside the results.
    /// Without it, <c>/v1/nsql</c> returns a bare array of rows and the generated SQL is lost.
    /// </summary>
    private const string NsqlJsonMediaType = "application/vnd.spiceai.nsql.v1+json";

    /// <summary>
    /// Asks the runtime to generate SQL without executing it.
    /// </summary>
    private const string NsqlSqlMediaType = "application/sql";

    /// <summary>
    /// Options used to serialize NSQL requests and deserialize NSQL responses.
    /// </summary>
    private static readonly JsonSerializerOptions NsqlJsonOptions = new()
    {
        PropertyNamingPolicy = null,
    };

    /// <summary>
    /// Answers a natural-language query by having the runtime's configured LLM generate SQL,
    /// then running it, via the <c>/v1/nsql</c> endpoint.
    /// </summary>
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
    public async Task<NsqlResponse> NsqlAsync(NsqlRequest request, CancellationToken cancellationToken = default)
    {
        var body = await DoNsqlRequestAsync(request, NsqlJsonMediaType, cancellationToken).ConfigureAwait(false);
        return ReadJson(
            "POST /v1/nsql",
            () => JsonSerializer.Deserialize<NsqlResponse>(body, NsqlJsonOptions) ?? new NsqlResponse());
    }

    /// <summary>
    /// Translates a natural-language query into SQL without running it, via the
    /// <c>/v1/nsql</c> endpoint.
    /// </summary>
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
    public async Task<string> NsqlGenerateSqlAsync(NsqlRequest request, CancellationToken cancellationToken = default)
    {
        var body = await DoNsqlRequestAsync(request, NsqlSqlMediaType, cancellationToken).ConfigureAwait(false);
        return body.Trim();
    }

    /// <summary>
    /// Posts <paramref name="request"/> to <c>/v1/nsql</c> asking for <paramref name="accept"/>,
    /// and returns the response body when the runtime answered with success.
    /// </summary>
    private async Task<string> DoNsqlRequestAsync(NsqlRequest request, string accept, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query, $"{nameof(request)}.{nameof(request.Query)}");
#else
        if (_disposed)
            throw new ObjectDisposedException(GetType().FullName);
        ThrowHelper.ThrowIfNull(request, nameof(request));
        ThrowHelper.ThrowIfNullOrWhiteSpace(request.Query, $"{nameof(request)}.{nameof(request.Query)}");
#endif

        var url = $"{_httpAddress}/v1/nsql";
        var json = JsonSerializer.Serialize(request, NsqlJsonOptions);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));

        var (status, body) = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);

        if (!IsSuccess(status))
        {
            // The runtime explains NSQL failures in the body - a missing or ambiguous model,
            // or SQL that would not run. Surface it rather than only the status code.
            throw TransportErrors.FromHttpStatus(
                status, $"NSQL request failed with status {(int)status}: {ExtractErrorMessage(body)}");
        }

        return body;
    }

    /// <summary>
    /// Sends a request and reads the whole response. This is the one place where the methods
    /// that report failures talk to the runtime, so it is where a failure of the connection
    /// becomes the exception the SDK throws.
    /// </summary>
    /// <param name="request">The request to send</param>
    /// <param name="cancellationToken">The caller's token</param>
    /// <returns>The status the runtime answered with, and the response body</returns>
    /// <exception cref="SpiceException">The runtime could not be reached, or did not answer in time</exception>
    /// <exception cref="OperationCanceledException">The caller's token was cancelled</exception>
    private async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
#if NET8_0_OR_GREATER
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
#else
            // netstandard2.0 has no CancellationToken overload for ReadAsStringAsync.
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#endif
            return (response.StatusCode, body);
        }
        catch (Exception ex) when (TransportErrors.FromHttpFailure(ex, cancellationToken) is { } failure)
        {
            throw failure;
        }
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status >= 200 && (int)status <= 299;

    /// <summary>
    /// Reads a response body the runtime answered a successful request with. A body the SDK
    /// cannot read is a failure of the runtime, so it surfaces as the SDK's exception and not
    /// as the parser's.
    /// </summary>
    /// <param name="request">The request the body answers, for the message</param>
    /// <param name="read">Parses the body</param>
    private static T ReadJson<T>(string request, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (JsonException ex)
        {
            throw new SpiceException(
                SpiceStatus.Internal, $"The runtime's answer to {request} could not be read: {ex.Message}", ex);
        }
    }

    private static readonly string[] ErrorMessageProperties = { "error", "message" };

    /// <summary>
    /// Pulls the runtime's error message out of a failed response body, falling back to
    /// the raw body when it is not the expected shape.
    /// </summary>
    /// <param name="body">The response body</param>
    /// <returns>The message to report</returns>
    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "(no response body)";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                // Most endpoints answer {"error": "..."}; the dataset endpoints {"message": "..."}.
                foreach (var property in ErrorMessageProperties)
                {
                    if (document.RootElement.TryGetProperty(property, out var message)
                        && message.ValueKind == JsonValueKind.String)
                    {
                        return message.GetString() ?? body;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON — fall through and report the body verbatim.
        }

        return body;
    }

    /// <summary>
    /// Releases all resources used by the <see cref="SpiceHttpClient"/>.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the unmanaged resources used by the <see cref="SpiceHttpClient"/> and optionally releases the managed resources.
    /// </summary>
    /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            _httpClient?.Dispose();
        }

        _disposed = true;
    }
}
