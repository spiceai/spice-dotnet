/*
Copyright 2026 The Spice.ai OSS Authors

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

using System.Reflection;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Spice;
using Spice.Query;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// The reader that <see cref="SpiceClient.SqlAsync"/> and <see cref="SpiceClient.SqlWithParamsAsync(string, object[])"/>
/// return: one SDK type for both, read with <c>await foreach</c> or batch by batch.
/// </summary>
[TestFixture]
public class QueryResultReaderTest
{
    private static readonly string[] Paths = { "SqlAsync", "SqlWithParamsAsync" };

    // The two interfaces the reader declares, and the two that IArrowArrayStream itself extends.
    private static readonly Type[] Interfaces =
    {
        typeof(IArrowArrayStream), typeof(IAsyncEnumerable<RecordBatch>), typeof(IArrowReader), typeof(IDisposable),
    };

    private static readonly string[] PublicMembers =
    {
        "Apache.Arrow.Schema Schema",
        "System.Collections.Generic.IAsyncEnumerator`1[Apache.Arrow.RecordBatch] GetAsyncEnumerator(System.Threading.CancellationToken)",
        "System.Threading.Tasks.ValueTask`1[Apache.Arrow.RecordBatch] ReadNextRecordBatchAsync(System.Threading.CancellationToken)",
        "Void Dispose()",
    };

    private static Task<QueryResultReader> Query(SpiceClient client, string path) => path == "SqlAsync"
        ? client.SqlAsync("SELECT 1")
        : client.SqlWithParamsAsync("SELECT $1", 1L);

    private static SpiceClient ClientFor(Microsoft.AspNetCore.Builder.WebApplication app) =>
        new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(0).Build();

    [Test]
    public void BothQueryMethods_DeclareTheReader()
    {
        var sql = typeof(SpiceClient).GetMethods().Where(method => method.Name == nameof(SpiceClient.SqlAsync)).ToArray();
        var sqlWithParams = typeof(SpiceClient).GetMethods()
            .Where(method => method.Name == nameof(SpiceClient.SqlWithParamsAsync)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(sql, Has.Length.EqualTo(1));
            Assert.That(sqlWithParams, Has.Length.EqualTo(2));
            Assert.That(sql.Concat(sqlWithParams).Select(method => method.ReturnType), Is.All.EqualTo(typeof(Task<QueryResultReader>)));
        });
    }

    // The public surface of the reader, so that a change to it is a decision and not an accident.
    [Test]
    public void TheReader_HasThisPublicSurface()
    {
        var type = typeof(QueryResultReader);
        var members = type
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(member => member is not MethodInfo { IsSpecialName: true })
            .Select(member => member.ToString())
            .OrderBy(member => member, StringComparer.Ordinal)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(type.IsSealed, Is.True);
            Assert.That(type.GetConstructors(), Is.Empty);
            Assert.That(type.GetInterfaces(), Is.EquivalentTo(Interfaces));
            Assert.That(members, Is.EqualTo(PublicMembers));
        });
    }

    [TestCaseSource(nameof(Paths))]
    public async Task TheSchema_IsKnownBeforeTheFirstRead(string path)
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        using var reader = await Query(client, path);

        Assert.That(reader.Schema.FieldsList.Select(field => field.Name).Single(), Is.EqualTo("one"));
    }

    [TestCaseSource(nameof(Paths))]
    public async Task TheReader_YieldsEveryBatch_WithAwaitForeach(string path)
    {
        var state = new ServerState { Result = ResultKind.Fixed, Batches = 3 };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        using var reader = await Query(client, path);
        var rows = 0;
        await foreach (var batch in reader)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        Assert.Multiple(async () =>
        {
            Assert.That(rows, Is.EqualTo(3));
            Assert.That(await reader.ReadNextRecordBatchAsync(), Is.Null, "the result has been read to its end");
        });
    }

    [TestCaseSource(nameof(Paths))]
    public async Task TheReader_IsAnArrowArrayStream(string path)
    {
        var state = new ServerState { Result = ResultKind.Fixed, Batches = 2 };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        using var reader = await Query(client, path);

        Assert.That(await CountBatchesAsync(reader), Is.EqualTo(2));
    }

    // Code written against Arrow's interface, which knows nothing of the SDK.
    private static async Task<int> CountBatchesAsync<TStream>(TStream stream)
        where TStream : IArrowArrayStream
    {
        var batches = 0;
        while (await stream.ReadNextRecordBatchAsync() is { } batch)
        {
            batch.Dispose();
            batches++;
        }

        return batches;
    }

    [TestCaseSource(nameof(Paths))]
    public async Task AwaitForeach_StopsReading_OnceTheTokenIsCancelled(string path)
    {
        var state = new ServerState { Result = ResultKind.Fixed, Batches = 50 };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();

        using var reader = await Query(client, path);
        var batches = 0;
        var thrown = Assert.CatchAsync<OperationCanceledException>(async () =>
        {
            await foreach (var batch in reader.WithCancellation(cancellation.Token))
            {
                batch.Dispose();
                batches++;
                cancellation.Cancel();
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(batches, Is.EqualTo(1));
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cancellation.Token));
        });
    }

    [TestCaseSource(nameof(Paths))]
    public async Task AReadAfterDispose_ThrowsObjectDisposed_AndDisposingTwiceIsFine(string path)
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var reader = await Query(client, path);
        reader.Dispose();
        reader.Dispose();

        Assert.ThrowsAsync<ObjectDisposedException>(async () => await reader.ReadNextRecordBatchAsync());

        if (path == "SqlWithParamsAsync")
        {
            await WaitForAsync(() => !state.ClosedHandles.IsEmpty);
            await Task.Delay(200);
            Assert.That(state.ClosedHandles, Has.Count.EqualTo(1), "the prepared statement is closed once");
        }
    }

    // A reader can be disposed by the code that reads it and, at the same moment, by whatever
    // gives up on it: a timeout, a cancellation callback, a shutdown. It ends once all the same.
    // The threads spin until they are released together, so that their calls overlap.
    [Test]
    public async Task DisposedFromSeveralThreadsAtOnce_ClosesThePreparedStatementOnce()
    {
        const int Rounds = 100;
        const int Threads = 4;

        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        for (var round = 0; round < Rounds; round++)
        {
            var reader = await client.SqlWithParamsAsync("SELECT $1", 1L);
            var waiting = 0;
            var release = false;
            var threads = Enumerable.Range(0, Threads)
                .Select(_ => new Thread(() =>
                {
                    Interlocked.Increment(ref waiting);
                    while (!Volatile.Read(ref release))
                    {
                        Thread.SpinWait(1);
                    }

                    reader.Dispose();
                }))
                .ToArray();

            foreach (var thread in threads)
            {
                thread.Start();
            }

            while (Volatile.Read(ref waiting) < Threads)
            {
                Thread.SpinWait(1);
            }

            Volatile.Write(ref release, true);
            foreach (var thread in threads)
            {
                thread.Join();
            }
        }

        await WaitForAsync(() => state.ClosedHandles.Count >= Rounds);
        await Task.Delay(500);

        Assert.That(state.ClosedHandles, Has.Count.EqualTo(Rounds), "one close for each statement");
    }

    // A batch that was read belongs to the caller, whichever method produced the reader. For a
    // result that was fetched whole, the reader releases what the caller did not take.
    [Test]
    public async Task AFetchedResult_LeavesTheBatchesThatWereReadToTheCaller_AndReleasesTheRestOnDispose()
    {
        var schema = new Schema.Builder().Build();
        var batches = new[] { new TrackedBatch(schema), new TrackedBatch(schema), new TrackedBatch(schema) };
        var reader = new QueryResultReader(schema, batches);

        var first = await reader.ReadNextRecordBatchAsync();
        reader.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.SameAs(batches[0]));
            Assert.That(batches.Select(batch => batch.Disposed), Is.EqualTo(OnlyTheFirstIsLeft));
        });
    }

    private static readonly bool[] OnlyTheFirstIsLeft = { false, true, true };

    // A fetched result is read from memory, and its reader can be disposed by one thread while
    // another reads it. Each batch is then handed out or released, never both.
    [Test]
    public void AFetchedResult_ReadAndDisposedAtOnce_HandsOutOrReleasesEachBatch()
    {
        const int Rounds = 2000;
        const int Batches = 256;
        var schema = new Schema.Builder().Build();
        var broken = new List<string>();

        for (var round = 0; round < Rounds && broken.Count == 0; round++)
        {
            var batches = Enumerable.Range(0, Batches).Select(_ => new TrackedBatch(schema)).ToArray();
            var reader = new QueryResultReader(schema, batches);
            var read = new List<RecordBatch>();
            Exception? failure = null;
            var waiting = 0;
            var release = false;
            var head = round % 200;

            void Run(Action body)
            {
                Interlocked.Increment(ref waiting);
                while (!Volatile.Read(ref release))
                {
                    Thread.SpinWait(1);
                }

                try
                {
                    body();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            var reading = new Thread(() => Run(() =>
            {
                while (reader.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult() is { } batch)
                {
                    read.Add(batch);
                }
            }));
            var disposing = new Thread(() => Run(() =>
            {
                Thread.SpinWait(head);
                reader.Dispose();
            }));

            reading.Start();
            disposing.Start();
            while (Volatile.Read(ref waiting) < 2)
            {
                Thread.SpinWait(1);
            }

            Volatile.Write(ref release, true);
            reading.Join();
            disposing.Join();

            if (failure != null)
            {
                broken.Add($"round {round}: {failure.GetType().Name}: {failure.Message}");
            }

            var handedOut = new HashSet<RecordBatch>(read);
            if (handedOut.Count != read.Count)
            {
                broken.Add($"round {round}: a batch was handed out twice");
            }

            foreach (var batch in batches)
            {
                var expected = handedOut.Contains(batch) ? 0 : 1;
                if (batch.Disposals != expected)
                {
                    broken.Add($"round {round}: a batch that was {(expected == 0 ? "handed out" : "not handed out")} was released {batch.Disposals} time(s)");
                    break;
                }
            }
        }

        Assert.That(broken, Is.Empty);
    }

    private sealed class TrackedBatch : RecordBatch
    {
        public TrackedBatch(Schema schema)
            : base(schema, System.Array.Empty<IArrowArray>(), 0)
        {
        }

        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        public bool Disposed => Disposals > 0;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _disposals);
            }

            base.Dispose(disposing);
        }
    }
}
