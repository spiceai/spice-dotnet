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
using Apache.Arrow.Types;
using Grpc.Core;
using Spice.Errors;

namespace SpiceTest;

/// <summary>
/// Covers the reader <c>SqlAsync</c> returns against a loopback Flight server: the schema and
/// batches it yields, that it reads one batch at a time, what disposing it does to the call,
/// and which failures <c>SqlAsync</c> retries.
/// </summary>
[TestFixture]
[NonParallelizable]
public class FlightResultStreamTest
{
    private static readonly TimeSpan Timeout = ScriptedFlightServer.Timeout;

    [Test]
    public async Task SqlAsync_ReturnsTheSchemaAndEveryBatchInOrder()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1, 2, 3));
        server.Script.Batches.Add(ScriptedFlightServer.Batch(4, 5));

        using var client = server.BuildClient();
        using var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);

        Assert.Multiple(() =>
        {
            Assert.That(results.Schema.FieldsList, Has.Count.EqualTo(1));
            Assert.That(results.Schema.GetFieldByIndex(0).Name, Is.EqualTo("n"));
            Assert.That(results.Schema.GetFieldByIndex(0).DataType.TypeId, Is.EqualTo(ArrowTypeId.Int64));
        });

        using var first = await results.ReadNextRecordBatchAsync();
        using var second = await results.ReadNextRecordBatchAsync();
        var end = await results.ReadNextRecordBatchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Values(first), Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(Values(second), Is.EqualTo(new long[] { 4, 5 }));
            Assert.That(end, Is.Null);
        });

        // Past the end the stream keeps reporting the end.
        Assert.That(await results.ReadNextRecordBatchAsync(), Is.Null);
    }

    [Test]
    public async Task SqlAsync_WithNoRows_ReturnsTheSchemaAndNoBatch()
    {
        await using var server = await ScriptedFlightServer.StartAsync();

        using var client = server.BuildClient();
        using var results = await client.SqlAsync("SELECT n FROM t WHERE false").WaitAsync(Timeout);

        Assert.That(results.Schema.GetFieldByIndex(0).Name, Is.EqualTo("n"));
        Assert.That(await results.ReadNextRecordBatchAsync(), Is.Null);
    }

    /// <summary>
    /// The server holds the second batch back until the test lets it go. A client that buffered
    /// the result before returning it could not hand over the first batch in the meantime.
    /// </summary>
    [Test]
    public async Task SqlAsync_HandsOverEachBatchAsTheRuntimeSendsIt()
    {
        var sendSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));
        server.Script.Batches.Add(ScriptedFlightServer.Batch(2));
        server.Script.BeforeBatch = (index, context) =>
            index == 1 ? sendSecond.Task.WaitAsync(context.CancellationToken) : Task.CompletedTask;

        using var client = server.BuildClient();
        using var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);

        using var first = await results.ReadNextRecordBatchAsync().AsTask().WaitAsync(Timeout);
        Assert.Multiple(() =>
        {
            Assert.That(Values(first), Is.EqualTo(new long[] { 1 }));
            Assert.That(server.Script.BatchesSent, Is.EqualTo(1), "the server is still holding the second batch");
        });

        var pending = results.ReadNextRecordBatchAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.That(pending.IsCompleted, Is.False, "the second read has nothing to return until the server sends it");

        sendSecond.SetResult();
        using var second = await pending.WaitAsync(Timeout);

        Assert.That(Values(second), Is.EqualTo(new long[] { 2 }));
        Assert.That(await results.ReadNextRecordBatchAsync(), Is.Null);
    }

    [Test]
    public async Task Dispose_BeforeTheLastBatch_CancelsTheCallOnTheRuntime()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));
        server.Script.Batches.Add(ScriptedFlightServer.Batch(2));
        server.Script.BeforeBatch = (index, context) =>
            index == 1 ? Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken) : Task.CompletedTask;

        using var client = server.BuildClient();
        var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);
        using (await results.ReadNextRecordBatchAsync().AsTask().WaitAsync(Timeout))
        {
        }

        Assert.That(server.Script.DoGetCancelled.Task.IsCompleted, Is.False, "the call is open while the stream is");

        results.Dispose();

        await server.Script.DoGetCancelled.Task.WaitAsync(Timeout);
        Assert.That(server.Script.BatchesSent, Is.EqualTo(1));
    }

    [Test]
    public async Task Dispose_MakesTheStreamUnusable_AndCanBeRepeated()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));

        using var client = server.BuildClient();
        var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);

        results.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(async () => await results.ReadNextRecordBatchAsync(), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(results.Dispose, Throws.Nothing);
            Assert.That(results.Schema.GetFieldByIndex(0).Name, Is.EqualTo("n"), "the schema stays readable");
        });
    }

    [Test]
    public async Task DisposingTheClient_LeavesNoCallOpenOnTheRuntime()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));
        server.Script.Batches.Add(ScriptedFlightServer.Batch(2));
        server.Script.BeforeBatch = (index, context) =>
            index == 1 ? Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken) : Task.CompletedTask;

        var client = server.BuildClient();
        using var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);

        client.Dispose();

        await server.Script.DoGetCancelled.Task.WaitAsync(Timeout);
    }

    // ==================== Retries ====================

    [Test]
    public async Task SqlAsync_RetriesPlanning_WhenTheRuntimeIsUnavailable()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(7));
        server.Script.OnGetFlightInfo = (call, _) => call == 1
            ? throw new RpcException(new Status(StatusCode.Unavailable, "the runtime is starting"))
            : Task.CompletedTask;

        using var client = server.BuildClient(maxRetries: 1);
        using var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);
        using var batch = await results.ReadNextRecordBatchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(server.Script.GetFlightInfoCalls, Is.EqualTo(2));
            Assert.That(Values(batch), Is.EqualTo(new long[] { 7 }));
        });
    }

    /// <summary>
    /// A query can fail part-way through running. Running it again from the client would repeat
    /// whatever it did before failing, so only asking for the result is retried.
    /// </summary>
    [Test]
    public async Task SqlAsync_DoesNotRetry_AQueryThatFailsOnceTheCallIsOpen()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.BeforeSchema = _ => throw new RpcException(new Status(StatusCode.Internal, "the query failed to execute"));

        using var client = server.BuildClient(maxRetries: 3);

        var ex = Assert.CatchAsync<SpiceException>(async () => await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Status, Is.EqualTo(SpiceStatus.Internal));
            Assert.That(server.Script.GetFlightInfoCalls, Is.EqualTo(1));
            Assert.That(server.Script.DoGetCalls, Is.EqualTo(1));
        });
    }

    private static long[] Values(RecordBatch? batch)
    {
        Assert.That(batch, Is.Not.Null);
        var column = (Int64Array)batch!.Column(0);
        return Enumerable.Range(0, column.Length).Select(i => column.GetValue(i)!.Value).ToArray();
    }
}
