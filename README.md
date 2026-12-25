# Dotnet Spice SDK

Dotnet SDK for Spice.ai.
- Supports the .NET versions that Microsoft supports: today, .NET 10 and .NET 11.
- Includes a .NET Standard 2.0 build for other runtimes. That build cannot apply custom TLS certificates; see [Custom Connection Settings](#custom-connection-settings).
- Asynchronous I/O.

## Install

```bash
dotnet add package spiceai
```

## Usage

<!-- NOTE: If you're changing the code examples below, make sure you update `tests/readme_test.rs`. -->

### Self-Hosted Spice Runtime

Follow the [quickstart guide](https://github.com/spiceai/spiceai?tab=readme-ov-file#%EF%B8%8F-quickstart-local-machine) to install and run Spice locally.

#### Initialize Client

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();
```

#### Sql

`SqlAsync` runs a query against the Flight endpoint and streams the results back synchronously:

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();

var data = await client.SqlAsync("SELECT * FROM my_table LIMIT 10;");
```

##### Parameterized Queries with Positional Placeholders

For queries with user input, use `SqlWithParamsAsync` with positional placeholders (`$1`, `$2`, etc.) instead of interpolating values into the SQL string. The query runs as a Flight SQL prepared statement over the same connection as `SqlAsync`, on every platform that .NET runs on, and supports explicit type specification:

```csharp
using Spice;
using Spice.Params;

using var client = new SpiceClientBuilder().Build();

// Basic usage with type inference
var data = await client.SqlWithParamsAsync(
    "SELECT * FROM products WHERE id = $1 AND price >= $2",
    42,           // Inferred as Int32
    10.50         // Inferred as Double
);

// Read the results as Arrow data
while (await data!.ReadNextRecordBatchAsync() is { } batch)
{
    // Process batch...
}
```

##### Explicit Type Control with the Param Class

Use the `Param` class for explicit control over Arrow data types:

```csharp
using Spice;
using Spice.Params;

using var client = new SpiceClientBuilder().Build();

// Explicitly typed parameters
var data = await client.SqlWithParamsAsync(
    "SELECT * FROM orders WHERE customer_id = $1 AND order_date >= $2 AND total > $3",
    Param.Int64(12345),                           // Explicit Int64
    Param.Date32(new DateTime(2024, 1, 1)),       // Date without time
    Param.Decimal128(100.00m, 10, 2)              // Decimal with precision/scale
);

// Supported Param types:
// - Integers: Param.Int8, Int16, Int32, Int64, UInt8, UInt16, UInt32, UInt64
// - Floating point: Param.Float, Double
// - Text/Binary: Param.String, Binary
// - Boolean: Param.Boolean
// - Date/Time: Param.Date32, Date64, Time32, Time64, Timestamp
// - Duration: Param.DurationSeconds, DurationMilliseconds, DurationMicroseconds, DurationNanoseconds
// - Decimal: Param.Decimal128, Decimal256
// - Null: Param.Null
```

`Param.Timestamp(DateTime | DateTimeOffset, unit)` binds the instant as a count of `unit` since the Unix epoch, flooring any finer remainder. A nanosecond timestamp only covers 1677-09-21 to 2262-04-11 UTC, so an instant outside that range throws `ArgumentOutOfRangeException` instead of binding a wrapped value; use `TimeUnit.Microsecond` for it. `Param.Timestamp(long, unit)` binds the number exactly as given.

##### Mixed Parameters

You can mix inferred and explicit types in the same query:

```csharp
var data = await client.SqlWithParamsAsync(
    "SELECT * FROM users WHERE name = $1 AND age > $2 AND verified = $3",
    "John",                    // Inferred as String
    Param.Int16(18),           // Explicit Int16
    true                       // Inferred as Boolean
);
```

#### Error Handling

A query that fails throws `SpiceException`. `SqlAsync`, `SqlWithParamsAsync` and the async query methods throw it, and so does a read from one of their result streams when the stream breaks before its end.

- `Status` is a `SpiceStatus` that says why the query failed.
- `Message` is the message the runtime sent.
- `InnerException` is the error of the underlying connection.

```csharp
using Spice;
using Spice.Errors;

using var client = new SpiceClientBuilder().Build();

try
{
    var data = await client.SqlAsync("SELECT * FROM no_such_table");
}
catch (SpiceException e) when (e.Status == SpiceStatus.InvalidArgument)
{
    Console.WriteLine($"The runtime rejected the query: {e.Message}");
}
catch (SpiceException e) when (e.Status == SpiceStatus.Unavailable)
{
    Console.WriteLine($"The runtime could not be reached: {e.Message}");
}
```

Each `SpiceStatus` has the name and the meaning of the [gRPC status code](https://grpc.io/docs/guides/status-codes/) the runtime reported. The ones you are most likely to see:

| `SpiceStatus` | When |
| --- | --- |
| `InvalidArgument` | The runtime rejected the query: invalid SQL, an unknown table or column, or a missing parameter value. |
| `FailedToAuthenticate` | The runtime did not accept the API key (gRPC `UNAUTHENTICATED`), or `Build()` could not sign in to Spice Cloud. |
| `PermissionDenied` | The API key is valid but does not allow the operation. |
| `Unavailable` | The runtime could not be reached, or is not serving requests. |
| `ResourceExhausted` | A limit was exceeded, such as a rate limit or the size of a message. |
| `Internal`, `Unknown` | The runtime reported an error of its own, or answered in a way the SDK could not use. |

The other values are `Cancelled`, `DeadlineExceeded`, `NotFound`, `AlreadyExists`, `FailedPrecondition`, `Aborted`, `OutOfRange`, `Unimplemented` and `DataLoss`.

Other failures use the standard .NET exceptions:

- Cancelling a call or a read through its `CancellationToken` throws `OperationCanceledException`. Cancelling a read ends its stream. The reader that `SqlAsync` returns observes a token only until its first batch arrives.
- An invalid argument, such as empty SQL or a parameter of a type that cannot be bound, throws `ArgumentException` before anything is sent.
- The HTTP methods (`RefreshDatasetAsync`, `SearchAsync`, `GetRuntimeStatusAsync` and the others) throw `HttpRequestException` for a failed request and `JsonException` for a response they cannot read.

`SqlAsync` and `SqlWithParamsAsync` repeat a call that fails with `Unavailable`, `DeadlineExceeded`, `Aborted`, `Internal` or `Unknown`, up to the number of times set with `WithMaxRetries` (3 by default), before they throw.

#### Refresh Dataset

Trigger a refresh of an accelerated dataset:

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();

await client.RefreshDatasetAsync("my_dataset");
```

##### Refresh Options

Override the dataset's configured refresh settings for a single refresh by passing
`RefreshOptions`. Any option left unset falls back to the dataset's Spicepod configuration.

```csharp
using Spice;
using Spice.Datasets;

using var client = new SpiceClientBuilder().Build();

await client.RefreshDatasetAsync("taxi_trips", new RefreshOptions()
    .WithRefreshSql("SELECT * FROM taxi_trips WHERE tip_amount > 10.0")
    .WithRefreshMode(RefreshMode.Append)
    .WithMaxJitter(TimeSpan.FromSeconds(10)));
```

Object initializer syntax works too:

```csharp
await client.RefreshDatasetAsync("taxi_trips", new RefreshOptions
{
    RefreshSql = "SELECT * FROM taxi_trips WHERE tip_amount > 10.0",
    RefreshMode = RefreshMode.Append,
    MaxJitter = TimeSpan.FromSeconds(10),
});
```

| Option | Type | Description |
| --- | --- | --- |
| `RefreshSql` | `string?` | The SQL statement used for this refresh. Defaults to the dataset's `refresh_sql`. |
| `RefreshMode` | `RefreshMode?` | `Full` replaces the accelerated data; `Append` adds newly returned rows. Defaults to the dataset's `refresh_mode`. |
| `MaxJitter` | `TimeSpan?` | Maximum jitter added before the refresh starts. Defaults to the dataset's `refresh_jitter_max`. |

All options are optional — leave any of them unset (`null`) to fall back to the dataset's configured value.

> **Note**: On-demand refreshes apply to the `full` and `append` refresh modes. Datasets accelerated with
> `changes` mode are kept up to date by change data capture and are not refreshed through this API.

#### Health and Readiness

`IsSpiceHealthyAsync` reports whether the runtime process is up. `IsSpiceReadyAsync` reports
whether it has finished loading every component and can serve queries — that is the one to gate
application startup on.

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();

if (await client.IsSpiceHealthyAsync())
{
    Console.WriteLine("Spice is up");
}

if (await client.IsSpiceReadyAsync())
{
    Console.WriteLine("Spice is ready to serve queries");
}
```

Both probes return `false` when the runtime is unreachable rather than throwing, so they can be
polled directly. Pass a `CancellationToken` to end the poll loop after a deadline — cancelling it
throws `OperationCanceledException` out of the in-flight probe call, so wrap the loop in a
`try`/`catch` (or let it propagate) rather than expecting a `false` result:

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

try
{
    while (!await client.IsSpiceReadyAsync(cts.Token))
    {
        await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
    }
}
catch (OperationCanceledException)
{
    // Did not become ready within 30 seconds.
}
```

On Spice.ai Cloud the readiness endpoint is authenticated — configure an API key with
`WithSpiceCloud` or `WithApiKey`.

#### Runtime Status

`GetRuntimeStatusAsync` reports each of the runtime's network-facing components (`http`, `flight`,
`metrics`, and `opentelemetry`) with the address it listens on and its state. Where
`IsSpiceReadyAsync` answers yes or no, this tells you which component is not ready.

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();

foreach (var component in await client.GetRuntimeStatusAsync())
{
    Console.WriteLine($"{component.Name,-14} {component.Endpoint,-18} {component.Status}");
}
```

Against a local runtime started with `spice run`:

```console
http           127.0.0.1:8090     Ready
flight         127.0.0.1:50051    Ready
metrics        N/A                Disabled
opentelemetry  127.0.0.1:50051    Ready
```

`Status` is a `ComponentStatus` (`Initializing`, `Ready`, `Disabled`, `Error`, `Refreshing`,
`ShuttingDown`, or `NotLoaded`). A state this SDK version does not recognize reads as `Unknown`,
and `StatusText` keeps the value the runtime sent. Unlike the probes above,
`GetRuntimeStatusAsync` throws `HttpRequestException` when the runtime is unreachable.

#### Custom Connection Settings

```csharp
using Spice;

// Connect to Spice on a custom host/port
using var client = new SpiceClientBuilder()
    .WithFlightAddress("grpc://my-server:50051")
    .WithHttpAddress("http://my-server:8090")
    .Build();

// Enable TLS for self-hosted Spice
using var tlsClient = new SpiceClientBuilder()
    .WithFlightAddress("grpc+tls://my-server:50051")
    .WithHttpAddress("https://my-server:8090")
    .WithTls(true)
    .Build();
```

`WithFlightAddress` accepts `grpc://`, `grpc+tcp://`, `grpc+tls://`, `http://`, and `https://` addresses.
`grpc+tls://` and `https://` connect over TLS. Any other scheme throws an `ArgumentException`.

The Flight client accepts messages of up to 100 MiB, the same limit the runtime applies to messages it receives.
The runtime sends each record batch as one message, so a batch of wide rows (nested columns, long strings) can be larger than gRPC's default of 4 MiB.

For a runtime whose certificate is signed by a private CA, or one that requires client certificates (mTLS), pass
the PEM files. On .NET 10 and later they apply to every call: `SqlAsync`, `SqlWithParamsAsync`, and the HTTP methods.

The .NET Standard 2.0 build of the SDK cannot apply them. In that build `SqlWithParamsAsync` throws
`NotSupportedException` when either is configured, and `SqlAsync` and the HTTP methods use the system trust store and
present no client certificate. An application that targets .NET 8 or .NET 9 gets the .NET Standard 2.0 build.

```csharp
using var mtlsClient = new SpiceClientBuilder()
    .WithFlightAddress("grpc+tls://my-server:50051")
    .WithHttpAddress("https://my-server:8090")
    .WithTlsRootCertificate("certs/ca.pem")
    .WithTlsClientCertificate("certs/client.pem", "certs/client.key") // optional, for mTLS
    .Build();
```

#### Local Runtime Secured with an API Key

When the runtime enables [API key auth](https://spiceai.org/docs/api/auth), pass the key as configured in
`spicepod.yaml`:

```csharp
using Spice;

using var client = new SpiceClientBuilder()
    .WithFlightAddress("grpc://localhost:50051")
    .WithHttpAddress("http://localhost:8090")
    .WithApiKey("my-runtime-key")
    .Build();
```

For any address other than Spice.ai Cloud, the key is sent as `Authorization: Bearer <key>` on Flight calls
and as `X-API-Key` on HTTP calls. Spice.ai Cloud keys (`appId|key`) sent to Spice.ai Cloud keep using the
Flight Basic auth handshake; HTTP calls send the full key as `X-API-Key` for every key and address.

### Spice.ai Cloud

#### Initialize Client

```csharp
using Spice;

using var client = new SpiceClientBuilder()
    .WithSpiceCloud("API_KEY")  // Automatically configures endpoints and enables TLS
    .Build();
```

#### Sql

```csharp
using Spice;

using var client = new SpiceClientBuilder()
    .WithSpiceCloud("API_KEY")
    .Build();

var data = await client.SqlAsync("SELECT * FROM eth.recent_blocks LIMIT 10;");
```

Use `SqlWithParamsAsync` with positional placeholders (`$1`, `$2`, etc.) for queries with user input — see [Parameterized Queries with Positional Placeholders](#parameterized-queries-with-positional-placeholders) above.

#### Refresh Dataset

```csharp
using Spice;
using Spice.Datasets;

using var client = new SpiceClientBuilder()
    .WithSpiceCloud("API_KEY")
    .Build();

await client.RefreshDatasetAsync("my_dataset");

// Or with refresh overrides for this refresh only
await client.RefreshDatasetAsync("my_dataset", new RefreshOptions()
    .WithRefreshMode(RefreshMode.Append));
```

#### Search

`SearchAsync` runs vector similarity, keyword, and hybrid search against datasets that have
an embedding column and a loaded embedding model.

```csharp
using Spice;
using Spice.Search;

using var client = new SpiceClientBuilder().Build();

var response = await client.SearchAsync(new SearchRequest("tickets to Tokyo")
{
    Datasets = new[] { "app_messages" },
    Limit = 3,
});

Console.WriteLine($"{response.Results.Count} matches in {response.DurationMs}ms");
foreach (var match in response.Results)
{
    Console.WriteLine($"{match.Dataset} {match.Score}");
}
```

Only `Text` is required. `Datasets` restricts the search — leave it unset to search every
dataset with an embedding column. `Limit` caps matches per dataset, `Where` applies an SQL
predicate before the search, and `AdditionalColumns` names extra columns to return. Setting
`Keywords` pre-filters the embedding column with a lexical search before the vector search
runs, making the search hybrid:

```csharp
var response = await client.SearchAsync(new SearchRequest("tickets to Tokyo")
{
    Where = "city = 'Tokyo'",
    AdditionalColumns = new[] { "timestamp" },
    Keywords = new[] { "plane", "tickets" },
});
```

Each `SearchMatch` carries the `Dataset` it was found in, its similarity `Score`, the
matched column values in `Matches`, the row's `PrimaryKey`, the columns requested via
`AdditionalColumns` in `Data`, and any `Metadata`. The runtime omits the last three when
empty; they default to empty dictionaries, so they can be read without a null check.

#### Active Query Management

`ListActiveQueriesAsync` reports the synchronous queries currently running on the runtime,
and `CancelActiveQueryAsync` cancels one by ID. The runtime doesn't hand a query's ID back
to the client that submitted it, so listing is the only way to find the ID that cancelling
needs.

```csharp
using Spice;
using Spice.Query;

using var client = new SpiceClientBuilder().Build();

var queries = await client.ListActiveQueriesAsync();
foreach (var query in queries)
{
    Console.WriteLine($"{query.QueryId} {query.Protocol} {query.SqlPreview}");
}

if (queries.Count > 0)
{
    await client.CancelActiveQueryAsync(queries[0].QueryId);
}
```

Both calls are scoped to the authenticated API key or client certificate — not to this
`SpiceClient` instance — and reach only the one runtime process behind this client's HTTP
endpoint. Runtime releases up to and including v2.1.5 do not scope either endpoint at all —
every caller sees and can cancel every query regardless of credential.

#### Async Queries

`QueryAsync` submits a query for asynchronous execution over Flight and returns an
`AsyncQuery` handle for polling status and fetching results, instead of streaming results
directly like `SqlAsync`. This requires the runtime to be running in distributed/scheduler mode.

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();

var query = await client.QueryAsync("SELECT * FROM taxi_trips");
await query.WaitAsync();

using var results = await query.GetResultsAsync();
```

`QueryWithParamsAsync` submits a parameterized query the same way, binding `$1`, `$2`,
etc. positionally. An `AsyncQuery` also exposes `GetStatusAsync` for a single status poll and
`CancelAsync` to request cancellation.

#### NSQL

`NsqlAsync` answers a natural-language question by having the runtime's configured LLM
generate SQL, then running it. `NsqlGenerateSqlAsync` translates the question into SQL
without running it. Both require an LLM model configured in the Spicepod.

```csharp
using Spice;
using Spice.Nsql;

using var client = new SpiceClientBuilder().Build();

var result = await client.NsqlAsync(new NsqlRequest("top 5 customers by revenue"));

Console.WriteLine(result.SQL);
foreach (var row in result.Data)
{
    Console.WriteLine(row["customer_id"]);
}

// Or generate the SQL without running it
var sql = await client.NsqlGenerateSqlAsync(new NsqlRequest("how many orders"));
```

### Memory Management

The `SpiceClient` implements `IDisposable` and should be properly disposed to release network resources (gRPC channels, HTTP clients). Use the `using` statement or `using` declaration for automatic disposal:

```csharp
// Using statement (automatically disposes when scope exits)
using (var client = new SpiceClientBuilder().WithSpiceCloud("API_KEY").Build())
{
    var data = await client.SqlAsync("SELECT * FROM tpch.customer LIMIT 10;");
    // Process data...
} // Client is disposed here

// Or using declaration (C# 8.0+)
using var client = new SpiceClientBuilder().WithSpiceCloud("API_KEY").Build();
var data = await client.SqlAsync("SELECT * FROM tpch.customer LIMIT 10;");
// Client is disposed at end of scope
```

**Important**: Always dispose of `SpiceClient` instances to prevent resource leaks, especially in long-running applications or when creating multiple client instances.

## Documentation

Check out our [Documentation](https://docs.spice.ai/sdks/dotnet-sdk) to learn more about how to use the Dotnet SDK.
