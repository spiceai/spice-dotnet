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


using Apache.Arrow;
using Apache.Arrow.Ipc;
using Grpc.Core;
using Spice;

namespace SpiceTest;

/// <summary>
/// Runs <c>SqlAsync</c> and <c>SqlWithParamsAsync</c> against a Spice runtime on localhost, to
/// check the result stream against what a real runtime sends. The queries use no dataset, so
/// an empty Spicepod is enough.
/// </summary>
/// <remarks>
/// Runs only when <c>USE_LOCALHOST=true</c>, with a runtime listening on <c>localhost:50051</c>:
/// <code>
/// USE_LOCALHOST=true dotnet test --filter "FullyQualifiedName~LocalRuntimeSqlTest"
/// </code>
/// </remarks>
[TestFixture]
public class LocalRuntimeSqlTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private SpiceClient _client = null!;

    [SetUp]
    public void Setup()
    {
        if (Environment.GetEnvironmentVariable("USE_LOCALHOST") != "true")
        {
            Assert.Ignore("Skipping test: set USE_LOCALHOST=true to run against a local Spice runtime.");
        }

        _client = new SpiceClientBuilder()
            .WithFlightAddress("grpc://localhost:50051")
            .WithMaxRetries(0)
            .Build();
    }

    [TearDown]
    public void TearDown()
    {
        _client?.Dispose();
    }

    [Test]
    public async Task ReturnsTheSchemaAndTheRows()
    {
        using var results = await _client.SqlAsync("SELECT 1 AS n, 'a' AS s").WaitAsync(Timeout);

        Assert.That(results.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(Columns));

        using var batch = await results.ReadNextRecordBatchAsync();
        Assert.Multiple(() =>
        {
            Assert.That(batch, Is.Not.Null);
            Assert.That(batch!.Length, Is.EqualTo(1));
            Assert.That(((Int64Array)batch.Column(0)).GetValue(0), Is.EqualTo(1));
        });
        Assert.That(await results.ReadNextRecordBatchAsync(), Is.Null);
    }

    private static readonly string[] Columns = { "n", "s" };

    [Test]
    public async Task ReturnsTheSchemaOfAResultWithNoRows()
    {
        using var results = await _client.SqlAsync("SELECT 1 AS n WHERE 1 = 0").WaitAsync(Timeout);

        Assert.That(results.Schema.GetFieldByIndex(0).Name, Is.EqualTo("n"));
        Assert.That(await CountRowsAsync(results), Is.Zero);
    }

    [Test]
    public async Task ReadsAResultOfManyBatchesToTheEnd()
    {
        using var results = await _client.SqlAsync("SELECT value FROM generate_series(1, 2000000) AS t(value)").WaitAsync(Timeout);

        var batches = 0;
        long rows = 0;
        while (await results.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                batches++;
                rows += batch.Length;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(2_000_000));
            Assert.That(batches, Is.GreaterThan(1));
        });
    }

    /// <summary>
    /// A stream abandoned after its first batch must not block the client: the next query on
    /// the same client runs.
    /// </summary>
    [Test]
    public async Task DisposingAResultEarly_LeavesTheClientUsable()
    {
        var results = await _client.SqlAsync("SELECT value FROM generate_series(1, 50000000) AS t(value)").WaitAsync(Timeout);
        using (var first = await results.ReadNextRecordBatchAsync())
        {
            Assert.That(first, Is.Not.Null);
        }

        results.Dispose();

        using var next = await _client.SqlAsync("SELECT 42 AS n").WaitAsync(Timeout);
        Assert.That(await CountRowsAsync(next), Is.EqualTo(1));
    }

    [Test]
    public async Task CancellingARead_ThrowsOperationCanceledException()
    {
        using var results = await _client.SqlAsync("SELECT value FROM generate_series(1, 50000000) AS t(value)").WaitAsync(Timeout);
        using var cts = new CancellationTokenSource();

        var read = 0;
        Assert.That(
            async () =>
            {
                while (await results.ReadNextRecordBatchAsync(cts.Token) is { } batch)
                {
                    batch.Dispose();
                    if (++read == 3)
                    {
                        cts.Cancel();
                    }
                }
            },
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(read, Is.EqualTo(3));
    }

    /// <summary>
    /// The runtime plans a query in <c>GetFlightInfo</c>, so one it cannot plan fails before any
    /// stream exists.
    /// </summary>
    [Test]
    public void AQueryThatCannotBePlanned_ThrowsFromSqlAsync()
    {
        var ex = Assert.CatchAsync<RpcException>(
            async () => await _client.SqlAsync("SELECT * FROM a_table_that_does_not_exist").WaitAsync(Timeout));

        Assert.That(ex!.StatusCode, Is.EqualTo(StatusCode.InvalidArgument));
    }

    /// <summary>
    /// The runtime sends the schema before it runs the query, so a query that fails while
    /// running fails on a read, with the schema already available.
    /// </summary>
    [Test]
    public async Task AQueryThatFailsWhileRunning_ThrowsFromTheRead()
    {
        using var results = await _client.SqlAsync("SELECT CAST(column1 AS INT) AS n FROM (VALUES ('x')) AS t").WaitAsync(Timeout);

        Assert.That(results.Schema.GetFieldByIndex(0).Name, Is.EqualTo("n"));
        Assert.That(async () => await CountRowsAsync(results), Throws.InstanceOf<RpcException>());
    }

    // ==================== SqlWithParamsAsync ====================
    //
    // These run through the native ADBC driver, and are skipped on a platform it does not ship for.

    [Test]
    public Task SqlWithParamsAsync_BindsValuesListedOneByOne() => WithDriverAsync(async () =>
    {
        using var results = await _client.SqlWithParamsAsync("SELECT $1 AS n, $2 AS s", 42, "a");

        Assert.That(results.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(Columns));

        using var batch = await results.ReadNextRecordBatchAsync();
        Assert.Multiple(() =>
        {
            Assert.That(((Int32Array)batch!.Column(0)).GetValue(0), Is.EqualTo(42));
            Assert.That(((StringArray)batch.Column(1)).GetString(0), Is.EqualTo("a"));
        });
    });

    [Test]
    public Task SqlWithParamsAsync_BindsACollection_WithAToken() => WithDriverAsync(async () =>
    {
        using var cts = new CancellationTokenSource(Timeout);
        using var results = await _client.SqlWithParamsAsync(
            "SELECT value FROM generate_series(1, 300000) AS t(value) WHERE value > $1",
            new List<object?> { Spice.Params.Param.Int64(100000) },
            cts.Token);

        long rows = 0;
        while (await results.ReadNextRecordBatchAsync(cts.Token) is { } batch)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        Assert.That(rows, Is.EqualTo(200_000));
    });

    [Test]
    public Task SqlWithParamsAsync_WithNoParameters_ReturnsAStream() => WithDriverAsync(async () =>
    {
        using var results = await _client.SqlWithParamsAsync("SELECT 1 AS n");

        Assert.That(await CountRowsAsync(results), Is.EqualTo(1));
    });

    [Test]
    public Task SqlWithParamsAsync_ReadWithACancelledToken_Throws_AndTheClientStaysUsable() => WithDriverAsync(async () =>
    {
        using (var results = await _client.SqlWithParamsAsync("SELECT $1 AS n", 1))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.That(async () => await results.ReadNextRecordBatchAsync(cts.Token), Throws.InstanceOf<OperationCanceledException>());
        }

        using var next = await _client.SqlWithParamsAsync("SELECT $1 AS n", 5);
        Assert.That(await CountRowsAsync(next), Is.EqualTo(1));
    });

    /// <summary>
    /// Runs <paramref name="test"/>, and skips it when the native ADBC driver is not available
    /// for this platform.
    /// </summary>
    private static async Task WithDriverAsync(Func<Task> test)
    {
        try
        {
            await test();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DllNotFoundException)
        {
            Assert.Ignore($"Skipping test: the ADBC FlightSQL native driver is not available: {ex.Message}");
        }
    }

    private static async Task<long> CountRowsAsync(IArrowArrayStream results)
    {
        long rows = 0;
        while (await results.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        return rows;
    }
}
