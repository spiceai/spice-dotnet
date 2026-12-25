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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Server;
using Apache.Arrow.Types;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Spice.Adbc;

namespace SpiceTest;

/// <summary>
/// Runs parameterized queries through the native ADBC FlightSQL driver on several threads
/// while other threads force garbage collections. Every collection suspends the query
/// threads with the .NET activation signal, wherever they are: in managed code, in the
/// driver's Go code, or on the way between the two. The process has to survive that, and
/// every row has to come back intact.
/// </summary>
/// <remarks>
/// The queries go to a Flight SQL server hosted in this process, so the test needs no Spice
/// runtime and runs wherever the driver loads and the GC suspends threads with a signal.
/// </remarks>
[TestFixture]
[NonParallelizable]
public class GoSignalStackStressTest
{
    private const int QueryThreads = 4;
    private const int CollectorThreads = 2;
    private const int BatchesPerQuery = 8;
    private const int RowsPerBatch = 256;
    private const long RowsPerQuery = BatchesPerQuery * RowsPerBatch;
    private static readonly TimeSpan StressDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(60);

    [Test]
    public async Task Test_ParameterizedQueries_SurviveForcedGarbageCollections()
    {
        if (!GoSignalStackFix.IsSupported)
        {
            Assert.Ignore("Only Linux x64/arm64 uses a signal to suspend threads for the GC.");
        }

        await using var app = await StartServerAsync();
        var address = $"grpc://{new Uri(app.Urls.First()).Authority}";
        var client = new SpiceAdbcClient(address, 0, null, null, null, false);
        var disposeClient = true;
        try
        {
            try
            {
                client.InitializeIfNeeded();
            }
            catch (FileNotFoundException) when (RuntimeInformation.OSArchitecture == Architecture.Arm64)
            {
                // The package ships no linux-arm64 driver. A missing driver on any other
                // architecture still fails the test.
                Assert.Ignore("The package ships no native ADBC FlightSQL driver for linux-arm64.");
            }

            var outcome = await RunStressAsync(client);

            // A thread that never returned is still inside the driver, so the client it uses
            // has to stay alive instead of being disposed underneath it.
            disposeClient = outcome.Stuck.Count == 0;

            var flags = GoSignalStackFix.GetActivationSignalFlags();
            Assert.Multiple(() =>
            {
                Assert.That(outcome.Stuck, Is.Empty, $"these threads did not finish within {JoinTimeout.TotalSeconds:F0} s");
                Assert.That(outcome.Failures, Is.Empty,
                    () => string.Join(Environment.NewLine, outcome.Failures.Select(f => f.ToString())));
                Assert.That(outcome.QueriesByThread, Has.All.GreaterThan(0),
                    "every query thread has to finish at least one query");
                Assert.That(outcome.Collections, Is.GreaterThan(0), "no collection was forced");
                Assert.That(flags, Is.Not.Null, "could not read the SIGRTMIN handler flags");
                Assert.That(flags!.Value & GoSignalStackFix.SaOnStack, Is.EqualTo(0),
                    $"SIGRTMIN handler flags 0x{flags.Value:x} have SA_ONSTACK again after the queries");
            });
        }
        finally
        {
            if (disposeClient)
            {
                client.Dispose();
            }
        }
    }

    private sealed record StressOutcome(
        IReadOnlyList<string?> Stuck, IReadOnlyCollection<Exception> Failures, long[] QueriesByThread, long Collections);

    /// <summary>
    /// Runs the query and collector threads for <see cref="StressDuration"/>, reports what
    /// they did, and returns it for the test to check.
    /// </summary>
    private static async Task<StressOutcome> RunStressAsync(SpiceAdbcClient client)
    {
        using var stop = new CancellationTokenSource();
        var failures = new ConcurrentQueue<Exception>();
        var queriesByThread = new long[QueryThreads];
        long batches = 0;
        long rows = 0;
        long collections = 0;

        var threads = new List<Thread>();
        for (var i = 0; i < QueryThreads; i++)
        {
            var index = i;
            threads.Add(new Thread(() =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        Interlocked.Add(ref batches, RunOneQuery(client));
                        Interlocked.Add(ref rows, RowsPerQuery);
                        Interlocked.Increment(ref queriesByThread[index]);
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            })
            { IsBackground = true, Name = $"stress-query-{i}" });
        }

        for (var i = 0; i < CollectorThreads; i++)
        {
            threads.Add(new Thread(() =>
            {
                var generation = 0;
                while (!stop.IsCancellationRequested)
                {
                    GC.Collect(generation++ % 3, GCCollectionMode.Forced, blocking: true);
                    Interlocked.Increment(ref collections);

                    // Back-to-back collections keep the query threads suspended, and they
                    // then make almost no driver calls. Leave them time to run in between.
                    Thread.Sleep(1);
                }
            })
            { IsBackground = true, Name = $"stress-collector-{i}" });
        }

        var clock = Stopwatch.StartNew();
        threads.ForEach(t => t.Start());
        while (clock.Elapsed < StressDuration && failures.IsEmpty)
        {
            await Task.Delay(50);
        }

        stop.Cancel();
        var joinClock = Stopwatch.StartNew();
        var stuck = new List<string?>();
        foreach (var thread in threads)
        {
            var left = JoinTimeout - joinClock.Elapsed;
            if (!thread.Join(left > TimeSpan.Zero ? left : TimeSpan.Zero))
            {
                stuck.Add(thread.Name);
            }
        }

        clock.Stop();

        long queries = 0;
        for (var i = 0; i < QueryThreads; i++)
        {
            queries += Interlocked.Read(ref queriesByThread[i]);
        }

        TestContext.Progress.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"GoSignalStackStressTest: {queries} parameterized queries, {Interlocked.Read(ref batches)} batches and " +
            $"{Interlocked.Read(ref rows)} rows read through the native driver on {QueryThreads} threads, with " +
            $"{Interlocked.Read(ref collections)} forced collections on {CollectorThreads} threads, in " +
            $"{clock.Elapsed.TotalSeconds:F1} s on {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.FrameworkDescription})."));

        return new StressOutcome(stuck, failures, queriesByThread, Interlocked.Read(ref collections));
    }

    /// <summary>
    /// Prepares, binds and executes one query, then reads and checks every row.
    /// Returns the number of batches read.
    /// </summary>
    private static int RunOneQuery(SpiceAdbcClient client)
    {
        using var stream = client.SqlWithParamsAsync("SELECT id, label FROM stress WHERE id >= $1", 0L)
            .GetAwaiter().GetResult();
        if (stream is null)
        {
            throw new InvalidDataException("The query returned no stream.");
        }

        long next = 0;
        var batches = 0;
        while (true)
        {
            using var batch = stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult();
            if (batch is null)
            {
                break;
            }

            var ids = (Int64Array)batch.Column("id");
            var labels = (StringArray)batch.Column("label");
            for (var i = 0; i < batch.Length; i++, next++)
            {
                var label = labels.GetString(i);
                if (ids.GetValue(i) != next || label != Label(next))
                {
                    throw new InvalidDataException(
                        $"Row {next} came back as id={ids.GetValue(i)}, label={label}.");
                }
            }

            batches++;
        }

        if (next != RowsPerQuery)
        {
            throw new InvalidDataException($"The query returned {next} rows instead of {RowsPerQuery}.");
        }

        return batches;
    }

    private static string Label(long id) => "row-" + id.ToString(CultureInfo.InvariantCulture);

    private static async Task<WebApplication> StartServerAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
            o.Listen(System.Net.IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc().AddFlightServer<PreparedStatementFlightServer>();
        var app = builder.Build();
        app.MapFlightEndpoint();
        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    /// <summary>
    /// The part of Flight SQL the driver uses for a parameterized query: create a prepared
    /// statement, take the bound parameters, return the result, close the statement. Every
    /// query gets the same rows.
    /// </summary>
    private sealed class PreparedStatementFlightServer : FlightServer
    {
        private static readonly Schema ResultSchema = new Schema.Builder()
            .Field(f => f.Name("id").DataType(Int64Type.Default).Nullable(false))
            .Field(f => f.Name("label").DataType(StringType.Default).Nullable(false))
            .Build();

        private static readonly RecordBatch[] Batches = BuildBatches();

        // ActionCreatePreparedStatementResult { prepared_statement_handle = "stress" },
        // packed in a google.protobuf.Any as Flight SQL requires.
        private static readonly ByteString PreparedStatement = new Any
        {
            TypeUrl = "type.googleapis.com/arrow.flight.protocol.sql.ActionCreatePreparedStatementResult",
            Value = ByteString.CopyFrom(new byte[] { 0x0A, 0x06 }.Concat(Encoding.ASCII.GetBytes("stress")).ToArray()),
        }.ToByteString();

        private static RecordBatch[] BuildBatches()
        {
            var batches = new RecordBatch[BatchesPerQuery];
            long id = 0;
            for (var b = 0; b < BatchesPerQuery; b++)
            {
                var ids = new Int64Array.Builder();
                var labels = new StringArray.Builder();
                for (var i = 0; i < RowsPerBatch; i++, id++)
                {
                    ids.Append(id);
                    labels.Append(Label(id));
                }

                batches[b] = new RecordBatch(ResultSchema, new IArrowArray[] { ids.Build(), labels.Build() }, RowsPerBatch);
            }

            return batches;
        }

        public override async Task DoAction(FlightAction request, IAsyncStreamWriter<FlightResult> responseStream,
            ServerCallContext context)
        {
            switch (request.Type)
            {
                case "CreatePreparedStatement":
                    await responseStream.WriteAsync(new FlightResult(PreparedStatement)).ConfigureAwait(false);
                    break;
                case "ClosePreparedStatement":
                    break;
                default:
                    throw new RpcException(new Status(StatusCode.Unimplemented, $"no handler for action {request.Type}"));
            }
        }

        public override async Task DoPut(FlightServerRecordBatchStreamReader requestStream,
            IAsyncStreamWriter<FlightPutResult> responseStream, ServerCallContext context)
        {
            // The bound parameters. Read them and answer with nothing, which the driver accepts.
            while (await requestStream.MoveNext().ConfigureAwait(false))
            {
                requestStream.Current.Dispose();
            }
        }

        public override Task<FlightInfo> GetFlightInfo(FlightDescriptor request, ServerCallContext context)
        {
            // When it connects, the driver also asks for optional server information with
            // another command, and takes a refusal to mean the server has none.
            var command = Any.Parser.ParseFrom(request.Command);
            if (!command.TypeUrl.EndsWith(".CommandPreparedStatementQuery", StringComparison.Ordinal))
            {
                throw new RpcException(new Status(StatusCode.Unimplemented, $"no handler for command {command.TypeUrl}"));
            }

            var endpoint = new FlightEndpoint(new FlightTicket("stress"), System.Array.Empty<FlightLocation>());
            return Task.FromResult(new FlightInfo(ResultSchema, request, new[] { endpoint }, RowsPerQuery, -1));
        }

        public override async Task DoGet(FlightTicket ticket, FlightServerRecordBatchStreamWriter responseStream,
            ServerCallContext context)
        {
            foreach (var batch in Batches)
            {
                await responseStream.WriteAsync(batch).ConfigureAwait(false);
            }
        }
    }
}
