# Dotnet Spice SDK

Dotnet SDK for Spice.ai.
- Supports the .NET versions that Microsoft supports: today, .NET 10 and .NET 11.
- Includes a .NET Standard 2.0 build for other runtimes. That build cannot apply custom TLS certificates; see [Custom Connection Settings](#custom-connection-settings).
- Asynchronous I/O.

## Install

```bash
dotnet add package spiceai
```

## Stability and Versioning

`SpiceAI` follows [Semantic Versioning](https://semver.org). From 1.0.0, the public API is every public type and member of the package, and it changes incompatibly only in a new major version. Minor versions add to the API. Patch versions fix defects.

Each pull request is checked against the last release with [.NET package validation](https://learn.microsoft.com/dotnet/fundamentals/apicompat/package-validation/overview), so a change that would break callers fails the build.

To move from 0.5.x, see the [upgrade guide](https://github.com/spiceai/spice-dotnet/blob/trunk/docs/upgrade_guides/v1.0.0.md).

## Usage

### Self-Hosted Spice Runtime

Follow the [quickstart guide](https://github.com/spiceai/spiceai?tab=readme-ov-file#%EF%B8%8F-quickstart-local-machine) to install and run Spice locally.

#### Initialize Client

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();
```

#### Sql

`SqlAsync` runs a query against the Flight endpoint and streams the results back as Arrow record batches:

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();

using var data = await client.SqlAsync("SELECT * FROM my_table LIMIT 10;");

await foreach (var batch in data)
{
    using (batch)
    {
        Console.WriteLine($"{batch.Length} rows, {batch.ColumnCount} columns");
    }
}
```

`SqlAsync`, `SqlWithParamsAsync` and `AsyncQuery.GetResultsAsync` return a `QueryResultReader` (namespace
`Spice.Query`), which reads the result as Arrow record batches:

- `Schema` is the schema of the result.
- `await foreach` reads every batch. Pass a token with `data.WithCancellation(token)`.
- `ReadNextRecordBatchAsync(cancellationToken)` reads one batch and returns `null` at the end of the result.
- The reader implements Arrow's `IArrowArrayStream`, so it can be passed to code that takes one.
- A read stops when its token is cancelled and throws `OperationCanceledException`. A read that was waiting for the runtime ends the result: it cannot be read further after that.
- Each batch belongs to you: dispose it when you are done with it.
- Dispose the reader when you are done with it, also when you stop before the end of the result.

The reader of `SqlAsync` and `SqlWithParamsAsync` reads each batch from the runtime when you ask for it, so a large
result is not held in memory. Disposing it before the end of the result ends the query's call to the runtime.

##### Parameterized Queries with Positional Placeholders

For queries with user input, use `SqlWithParamsAsync` with positional placeholders (`$1`, `$2`, etc.) instead of interpolating values into the SQL string. The query runs as a Flight SQL prepared statement over the same connection as `SqlAsync`, on every platform that .NET runs on, and supports explicit type specification:

```csharp
using Spice;
using Spice.Params;

using var client = new SpiceClientBuilder().Build();

// Basic usage with type inference
using var data = await client.SqlWithParamsAsync(
    "SELECT * FROM products WHERE id = $1 AND price >= $2",
    42,           // Inferred as Int32
    10.50         // Inferred as Double
);

// Read the results as Arrow data
await foreach (var batch in data)
{
    // Process batch...
}
```

A `decimal` binds as `Decimal128(38, 10)`. The scale follows the value when that type cannot hold it: `0.12345678901m` binds as `Decimal128(38, 11)`, and a value with 29 integer digits as `Decimal128(38, 9)`. Use `Param.Decimal128(value, precision, scale)` to choose the type yourself. It binds any value that type holds exactly, whatever trailing zeros the `decimal` carries (`19.990m` as `Decimal128(10, 2)`), and throws `ArgumentException` for one it cannot hold.

A type Arrow does not define is refused with `ArgumentException` before the query is sent: a precision outside 1 to 38 (`Decimal128`) or 1 to 76 (`Decimal256`), a scale greater than the precision, or `Param.WithType` with a `Time32Type` in microseconds or nanoseconds or a `Time64Type` in seconds or milliseconds.

A `Param.Time32` or `Param.Time64` count is a time of day, from 0 up to but not including 24 hours in its unit. A count outside that, such as a negative one or nanoseconds passed as microseconds, is refused with `ArgumentException` before the query is sent.

A `string` parameter of `SqlWithParamsAsync` is sent as UTF-8. One with an unpaired surrogate has no UTF-8 encoding, and is refused with `ArgumentException` before the query is sent.

##### Explicit Type Control with the Param Class

Use the `Param` class for explicit control over Arrow data types:

```csharp
using Spice;
using Spice.Params;

using var client = new SpiceClientBuilder().Build();

// Explicitly typed parameters
using var data = await client.SqlWithParamsAsync(
    "SELECT * FROM orders WHERE customer_id = $1 AND order_date >= $2 AND total > $3",
    Param.Int64(12345),                           // Explicit Int64
    Param.Date32(new DateTime(2024, 1, 1)),       // Date without time
    Param.Decimal128(100.00m, 10, 2)              // Decimal with precision/scale
);

// Supported Param types:
// - Integers: Param.Int8, Int16, Int32, Int64, UInt8, UInt16, UInt32, UInt64
// - Floating point: Param.Float, Double, HalfFloat
// - Text/Binary: Param.String, LargeString, Binary, LargeBinary, FixedSizeBinary
// - Boolean: Param.Boolean
// - Date/Time: Param.Date32, Date64, Time32, Time64, Timestamp
// - Duration: Param.Duration (a TimeSpan or a count of microseconds, sent as Int64 microseconds)
// - Interval: Param.MonthInterval, DayTimeInterval, MonthDayNanoInterval
// - Decimal: Param.Decimal128, Decimal256
// - Null: Param.Null
```

`Param.FixedSizeBinary(bytes, byteWidth)` takes exactly `byteWidth` bytes; any other length throws `ArgumentException` when the query is sent.

`Param.Timestamp(DateTime | DateTimeOffset, unit)` binds the instant as a count of `unit` since the Unix epoch, flooring any finer remainder. A nanosecond timestamp only covers 1677-09-21 to 2262-04-11 UTC, so an instant outside that range throws `ArgumentOutOfRangeException` instead of binding a wrapped value; use `TimeUnit.Microsecond` for it. `Param.Timestamp(long, unit)` binds the number exactly as given.

##### Mixed Parameters

You can mix inferred and explicit types in the same query:

```csharp
using var data = await client.SqlWithParamsAsync(
    "SELECT * FROM users WHERE name = $1 AND age > $2 AND verified = $3",
    "John",                    // Inferred as String
    Param.Int16(18),           // Explicit Int16
    true                       // Inferred as Boolean
);
```

#### Cancellation

Every `...Async` method takes a `CancellationToken`. Cancelling it stops the call to the runtime that is under way
and throws `OperationCanceledException`.

```csharp
using Spice;

using var client = new SpiceClientBuilder().Build();
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

using var data = await client.SqlAsync("SELECT * FROM my_table", cts.Token);

await foreach (var batch in data.WithCancellation(cts.Token))
{
    using (batch)
    {
        // Process batch...
    }
}
```

The token passed to `SqlAsync` or `SqlWithParamsAsync` covers starting the query: each call to the runtime that is
made before the reader is returned, the waits between retries, and the wait for the schema of the result. It does
not govern the reader. Each read takes a token of its own, and cancelling a read that is waiting for the runtime
ends the result.

A token cannot follow a `params` array. To cancel a parameterized query, pass the parameters as a collection:

```csharp
using var data = await client.SqlWithParamsAsync(
    "SELECT * FROM products WHERE id = $1 AND price >= $2",
    new object?[] { 42, 10.50 },
    cts.Token);
```

`QueryWithParamsAsync` has the same pair of overloads. A token passed after the values of a `params` call
(`SqlWithParamsAsync(sql, 42, cts.Token)`) would bind as a third parameter, so both methods reject it with an
`ArgumentException`.

A call that ends as cancelled while your token is not cancelled, because the runtime or something between the
client and the runtime cancelled it, throws `SpiceException` with `SpiceStatus.Cancelled`, not
`OperationCanceledException`.

#### Error Handling

A call to the runtime that fails throws `SpiceException`. Every method that talks to the runtime throws it: `SqlAsync`, `SqlWithParamsAsync`, the async query methods, and the HTTP methods (`RefreshDatasetAsync`, `SearchAsync`, `GetRuntimeStatusAsync`, `ListActiveQueriesAsync`, `CancelActiveQueryAsync`, `NsqlAsync` and `NsqlGenerateSqlAsync`). A read from a result also throws it when the stream breaks before its end.

- `Status` is a `SpiceStatus` that says why the call failed.
- `Message` is the message the runtime sent.
- `InnerException` is the error of the underlying connection, when there is one.

```csharp
using Spice;
using Spice.Errors;

using var client = new SpiceClientBuilder().Build();

try
{
    using var data = await client.SqlAsync("SELECT * FROM no_such_table");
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

Each `SpiceStatus` has the name and the meaning of a [gRPC status code](https://grpc.io/docs/guides/status-codes/). A Flight call reports the code the runtime sent. An HTTP call reports the status that matches the HTTP status code of the response, so a failure reads the same on both:

| `SpiceStatus` | When | HTTP status code |
| --- | --- | --- |
| `InvalidArgument` | The runtime rejected the request: invalid SQL, an unknown table or column, a missing parameter value. | 400, 422 |
| `FailedToAuthenticate` | The runtime did not accept the API key (gRPC `UNAUTHENTICATED`). | 401 |
| `PermissionDenied` | The API key is valid but does not allow the operation. | 403 |
| `NotFound` | What the request names does not exist. | 404 |
| `FailedPrecondition` | The runtime is not in a state to do what was asked. | 409 |
| `ResourceExhausted` | A limit was exceeded, such as a rate limit or the size of a message. | 429 |
| `Unavailable` | The runtime could not be reached, or is not serving requests. | 502, 503 |
| `DeadlineExceeded` | The runtime, or the request, ran out of time. | 408, 504 |
| `Unimplemented` | The runtime does not support the operation. | 501 |
| `Internal` | The runtime reported an error of its own, or answered in a way the SDK could not read. | 500 |
| `Cancelled` | The call was cancelled, and not by the caller's token. | 499 |
| `Unknown` | The failure fits none of the others. | any other |

The other values are `AlreadyExists`, `Aborted`, `OutOfRange` and `DataLoss`.

`Build()` signs in to Spice Cloud when it is given a Spice Cloud key. It throws `SpiceException` with `FailedToAuthenticate` when the key is refused, and with the status of what went wrong otherwise, such as `Unavailable` when Spice Cloud cannot be reached.

Other failures use the standard .NET exceptions:

- Cancelling a call or a read through its `CancellationToken` throws `OperationCanceledException`; see [Cancellation](#cancellation).
- An invalid argument throws `ArgumentException` before anything is sent: empty SQL, a parameter of a type that cannot be bound, or a `Param` whose value its Arrow type cannot carry, such as `new Param("abc", new Int32Type())`.
- A configuration that cannot work throws from `Build()`; see [Custom Connection Settings](#custom-connection-settings).

`SqlAsync` and `SqlWithParamsAsync` repeat the steps that come before the result is fetched when the call to the runtime in one of them ends with `Unavailable`, `DeadlineExceeded`, `Aborted`, `Internal` or `Unknown`, up to the number of times set with `WithMaxRetries` (3 by default), before they throw. For a parameterized query those steps are creating the statement, binding its parameters and asking for the result. A repeat starts again from the first step, so the statement and the values of its parameters are sent again. A `SpiceException` that the SDK raises for an answer it cannot use is not repeated, whatever its status.

Each retry is reported as a warning through `System.Diagnostics.Trace`, with the wait before the next attempt and the error. Add a listener to see them, for example `Trace.Listeners.Add(new ConsoleTraceListener())`. The SDK writes nothing to standard output.

Fetching the result is not repeated. A failure there does not say whether the runtime ran the statement, so the SDK does not send it again: a statement that changes data would change it twice. Send the query again yourself when that is safe.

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
`GetRuntimeStatusAsync` throws `SpiceException` with `SpiceStatus.Unavailable` when the runtime is unreachable.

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

TLS is asked for with `WithTls()`, `WithTlsRootCertificate` or `WithTlsClientCertificate`. An address passed to
`WithFlightAddress` or `WithHttpAddress` whose scheme has no TLS (`grpc://`, `grpc+tcp://`, `http://`) contradicts
that, and `Build()` throws `InvalidOperationException` instead of connecting without TLS. With TLS asked for, the
HTTP address must be an `https://` address. An address that is not
set stays at its local default (`http://localhost:50051`, `http://localhost:8090`), which has no TLS: the client is
built, and the calls that would use that address throw `InvalidOperationException`. Set both addresses when both
are used.

The same holds without a TLS setting when one address is passed with a scheme that has TLS and the other is not
set: the calls that would go to the local default throw `InvalidOperationException`, so that a request, and the API
key with it, is not sent without TLS by default. Pass the other address too. An address without TLS that you pass
is used as given.

The Flight client accepts messages of up to 100 MiB, the same limit the runtime applies to messages it receives.
The runtime sends each record batch as one message, so a batch of wide rows (nested columns, long strings) can be larger than gRPC's default of 4 MiB.

For a runtime whose certificate is signed by a private CA, or one that requires client certificates (mTLS), pass
the PEM files. On .NET 10 and later they apply to every call: `SqlAsync`, `SqlWithParamsAsync`, and the HTTP methods.

With `WithTlsRootCertificate`, the CA in the file is the only trust anchor: the system certificate store is not
used. The server's certificate must chain to that CA and must be issued for the host in the address.

The .NET Standard 2.0 build of the SDK cannot apply them. In that build `Build()` throws `NotSupportedException`
when either is configured. Without them, that build verifies the server against the system trust store. An
application that targets .NET 8 or .NET 9 gets the .NET Standard 2.0 build.

```csharp
using var mtlsClient = new SpiceClientBuilder()
    .WithFlightAddress("grpc+tls://my-server:50051")
    .WithHttpAddress("https://my-server:8090")
    .WithTlsRootCertificate("certs/ca.pem")
    .WithTlsClientCertificate("certs/client.pem", "certs/client.key") // optional, for mTLS
    .Build();
```

`WithTlsRootCertificate` and `WithTlsClientCertificate` throw `ArgumentNullException` for a path that is `null`, and
`ArgumentException` for a path that is empty or only white space. A file that cannot be read fails in `Build()`.

Each `Build()` returns a new client with its own connections. A client keeps the settings it was built with:
changing the builder, building again, or disposing another client does not affect it.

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

using var data = await client.SqlAsync("SELECT * FROM eth.recent_blocks LIMIT 10;");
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

await foreach (var batch in results)
{
    using (batch)
    {
        // Process batch...
    }
}
```

`GetResultsAsync` fetches the whole result before it returns, and returns it in a `QueryResultReader`, the type
`SqlAsync` returns. Disposing the reader releases the batches that were not read.

`QueryWithParamsAsync` submits a parameterized query the same way, binding `$1`, `$2`,
etc. positionally. The values travel as JSON, so each must be a string, a number, a boolean or `null`
(a `Param` is sent as the value it holds); an array, an object, `NaN` or an infinity throws
`ArgumentException` before the query is submitted. An `AsyncQuery` also exposes `GetStatusAsync` for a single status poll and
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

Console.WriteLine(result.Sql);
foreach (var row in result.Data)
{
    Console.WriteLine(row["customer_id"]);
}

// Or generate the SQL without running it
var sql = await client.NsqlGenerateSqlAsync(new NsqlRequest("how many orders"));
```

### Memory Management

`SpiceClient` holds a gRPC channel and an HTTP client. Create one client for the lifetime of the application, share it between threads, and dispose it when the application shuts down:

```csharp
using Spice;

// Using declaration: the client is disposed at the end of the scope
using var client = new SpiceClientBuilder().WithSpiceCloud("API_KEY").Build();

// Each result is a reader of its own, and is disposed on its own
using var data = await client.SqlAsync("SELECT * FROM tpch.customer LIMIT 10;");
```

**Important**: Always dispose of `SpiceClient` instances to prevent resource leaks. Each `Build()` returns a new client, so dispose every client that is built.

Dispose each `QueryResultReader` as well, and each record batch read from it. The reader of `SqlAsync` or `SqlWithParamsAsync` holds an open call to the runtime until it is read to its end or disposed. Disposing the reader of a parameterized query closes its prepared statement on the runtime. Disposing the client waits up to five seconds for closes that are still on their way.

## Documentation

Check out our [Documentation](https://docs.spice.ai/sdks/dotnet-sdk) to learn more about how to use the Dotnet SDK.
