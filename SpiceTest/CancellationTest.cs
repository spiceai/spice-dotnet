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


using System.Text.Json;
using Apache.Arrow;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Spice;
using Spice.Datasets;
using Spice.Errors;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// Covers the <see cref="CancellationToken"/> of each method that gained one in 1.0: that
/// cancelling it throws <see cref="OperationCanceledException"/> carrying that token, that the
/// call it was passed to stops on the server, and that a call the runtime cancels is a
/// <see cref="SpiceException"/> instead. Uses loopback servers; no Spice runtime is required.
/// </summary>
[TestFixture]
[NonParallelizable]
public class CancellationTest
{
    private static readonly TimeSpan Timeout = ScriptedFlightServer.Timeout;

    private static Task Never(ServerCallContext context) =>
        Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);

    // ==================== SqlAsync ====================

    [Test]
    public async Task SqlAsync_WithACancelledToken_DoesNotCallTheRuntime()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.That(async () => await client.SqlAsync("SELECT 1", cts.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(server.Script.GetFlightInfoCalls, Is.Zero);
    }

    [Test]
    public async Task SqlAsync_CancelledWhileTheRuntimePlans_ThrowsAndStopsTheCall()
    {
        var planning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.OnGetFlightInfo = (_, context) =>
        {
            planning.TrySetResult();
            return Never(context);
        };

        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();

        var pending = client.SqlAsync("SELECT 1", cts.Token);
        await planning.Task.WaitAsync(Timeout);
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Timeout));
        await server.Script.GetFlightInfoCancelled.Task.WaitAsync(Timeout);
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(server.Script.DoGetCalls, Is.Zero);
        });
    }

    [Test]
    public async Task SqlAsync_CancelledBeforeTheSchemaArrives_ThrowsAndStopsTheCall()
    {
        var executing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.BeforeSchema = context =>
        {
            executing.TrySetResult();
            return Never(context);
        };

        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();

        var pending = client.SqlAsync("SELECT 1", cts.Token);
        await executing.Task.WaitAsync(Timeout);
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Timeout));
        await server.Script.DoGetCancelled.Task.WaitAsync(Timeout);
        Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
    }

    /// <summary>
    /// Without the token the client would wait out every retry: 1.5 s, then 3 s, then 4.5 s.
    /// </summary>
    [Test]
    public async Task SqlAsync_CancelledWhileWaitingToRetry_ThrowsWithoutRetrying()
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.OnGetFlightInfo = (_, _) =>
        {
            failed.TrySetResult();
            throw new RpcException(new Status(StatusCode.Unavailable, "the runtime is starting"));
        };

        using var client = server.BuildClient(maxRetries: 3);
        using var cts = new CancellationTokenSource();

        var pending = client.SqlAsync("SELECT 1", cts.Token);
        await failed.Task.WaitAsync(Timeout);
        cts.Cancel();

        Assert.That(async () => await pending.WaitAsync(Timeout), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(server.Script.GetFlightInfoCalls, Is.EqualTo(1));
    }

    /// <summary>
    /// The token given to <c>SqlAsync</c> covers starting the query. A caller that passes a
    /// timeout for that must not lose the stream when the timeout fires later.
    /// </summary>
    [Test]
    public async Task SqlAsync_TokenCancelledAfterItReturns_LeavesTheStreamReadable()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));
        server.Script.Batches.Add(ScriptedFlightServer.Batch(2));

        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();
        using var results = await client.SqlAsync("SELECT n FROM t", cts.Token).WaitAsync(Timeout);

        cts.Cancel();

        long rows = 0;
        while (await results.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(2));
            Assert.That(server.Script.DoGetCancelled.Task.IsCompleted, Is.False);
        });
    }

    [Test]
    public async Task Read_WithACancelledToken_Throws()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));

        using var client = server.BuildClient();
        using var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.That(async () => await results.ReadNextRecordBatchAsync(cts.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Read_CancelledWhileWaitingForABatch_ThrowsAndStopsTheCall()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.Batches.Add(ScriptedFlightServer.Batch(1));
        server.Script.Batches.Add(ScriptedFlightServer.Batch(2));
        server.Script.BeforeBatch = (index, context) =>
        {
            if (index == 0)
            {
                return Task.CompletedTask;
            }

            waiting.TrySetResult();
            return Never(context);
        };

        using var client = server.BuildClient();
        using var results = await client.SqlAsync("SELECT n FROM t").WaitAsync(Timeout);
        using (await results.ReadNextRecordBatchAsync().AsTask().WaitAsync(Timeout))
        {
        }

        using var cts = new CancellationTokenSource();
        var pending = results.ReadNextRecordBatchAsync(cts.Token).AsTask();
        await waiting.Task.WaitAsync(Timeout);
        cts.Cancel();

        Assert.That(async () => await pending.WaitAsync(Timeout), Throws.InstanceOf<OperationCanceledException>());
        await server.Script.DoGetCancelled.Task.WaitAsync(Timeout);
    }

    // ==================== QueryAsync and QueryWithParamsAsync ====================

    [Test]
    public async Task QueryAsync_CancelledWhileSubmitting_ThrowsAndStopsTheCall()
    {
        var submitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.OnDoAction = context =>
        {
            submitting.TrySetResult();
            return Never(context);
        };

        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();

        var pending = client.QueryAsync("SELECT 1", cts.Token);
        await submitting.Task.WaitAsync(Timeout);
        cts.Cancel();

        Assert.That(async () => await pending.WaitAsync(Timeout), Throws.InstanceOf<OperationCanceledException>());
        await server.Script.DoActionCancelled.Task.WaitAsync(Timeout);
    }

    [Test]
    public async Task QueryWithParamsAsync_CancelledWhileSubmitting_ThrowsAndStopsTheCall()
    {
        var submitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await ScriptedFlightServer.StartAsync();
        server.Script.OnDoAction = context =>
        {
            submitting.TrySetResult();
            return Never(context);
        };

        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();

        var pending = client.QueryWithParamsAsync("SELECT * FROM t WHERE id = $1", new object?[] { 42 }, cts.Token);
        await submitting.Task.WaitAsync(Timeout);
        cts.Cancel();

        Assert.That(async () => await pending.WaitAsync(Timeout), Throws.InstanceOf<OperationCanceledException>());
        await server.Script.DoActionCancelled.Task.WaitAsync(Timeout);
    }

    [Test]
    public async Task QueryWithParamsAsync_WithACancelledToken_DoesNotCallTheRuntime()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.That(
            async () => await client.QueryWithParamsAsync("SELECT * FROM t WHERE id = $1", new object?[] { 42 }, cts.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(server.Script.ActionBodies, Is.Empty);
    }

    [Test]
    public async Task QueryWithParamsAsync_WithACollectionAndAToken_SendsEachValueAsAParameter()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();

        var query = await client.QueryWithParamsAsync(
            "SELECT * FROM t WHERE id = $1 AND name = $2",
            new List<object?> { 42, "a" },
            cts.Token);

        Assert.That(query.Id, Is.EqualTo("q-1"));
        using var body = JsonDocument.Parse(server.Script.ActionBodies.Single());
        var parameters = body.RootElement.GetProperty("parameters");
        Assert.Multiple(() =>
        {
            Assert.That(parameters.GetArrayLength(), Is.EqualTo(2));
            Assert.That(parameters[0].GetInt32(), Is.EqualTo(42));
            Assert.That(parameters[1].GetString(), Is.EqualTo("a"));
        });
    }

    /// <summary>
    /// Which overload a call binds to decides what the runtime receives. A collection binds
    /// element by element; an array, values listed one by one, and a single string bind as
    /// they did before the collection overload existed.
    /// </summary>
    [Test]
    public async Task QueryWithParamsAsync_SendsTheSameParameters_HoweverTheyArePassed()
    {
        const string sql = "SELECT * FROM t WHERE a = $1 AND b = $2";

        await using var server = await ScriptedFlightServer.StartAsync();
        using var client = server.BuildClient();

        await client.QueryWithParamsAsync(sql, new List<object?> { 42, "a" });
        await client.QueryWithParamsAsync(sql, new object?[] { 42, "a" });
        await client.QueryWithParamsAsync(sql, 42, "a");
        string[] strings = { "a", "b" };
        await client.QueryWithParamsAsync(sql, strings);
        await client.QueryWithParamsAsync(sql, "a");

        var sent = server.Script.ActionBodies
            .Select(body =>
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.GetProperty("parameters").GetRawText();
            })
            .ToArray();

        Assert.That(sent, Is.EqualTo(ExpectedParameters));
    }

    private static readonly string[] ExpectedParameters =
    {
        """[42,"a"]""",
        """[42,"a"]""",
        """[42,"a"]""",
        """["a","b"]""",
        """["a"]""",
    };

    /// <summary>
    /// The compiler accepts a token after the values of a <c>params</c> call and binds it as one
    /// more parameter. The query must not run that way, silently uncancellable.
    /// </summary>
    [Test]
    public async Task ATokenPassedAsAQueryParameter_IsRejectedBeforeTheQueryRuns()
    {
        await using var server = await ScriptedFlightServer.StartAsync();
        using var client = server.BuildClient();
        using var cts = new CancellationTokenSource();

        var submit = Assert.ThrowsAsync<ArgumentException>(
            async () => await client.QueryWithParamsAsync("SELECT * FROM t WHERE id = $1", 42, cts.Token));
        var sql = Assert.ThrowsAsync<ArgumentException>(
            async () => await client.SqlWithParamsAsync("SELECT * FROM t WHERE id = $1", 42, cts.Token));

        Assert.Multiple(() =>
        {
            Assert.That(submit!.Message, Does.Contain("QueryWithParamsAsync(sql, new object?[] { ... }, cancellationToken)"));
            Assert.That(sql!.Message, Does.Contain("SqlWithParamsAsync(sql, new object?[] { ... }, cancellationToken)"));
            Assert.That(server.Script.ActionBodies, Is.Empty);
        });
    }

    // ==================== SqlWithParamsAsync ====================

    // The calls a parameterized query makes before its result can be read, in order.
    private static readonly string[] PreparedStatementCalls =
    {
        CreatePreparedStatement, DoPutRpc, GetFlightInfoRpc, DoGetRpc,
    };

    private static SpiceClient ClientFor(WebApplication app, int maxRetries = 0) =>
        new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(maxRetries).Build();

    [Test]
    public async Task SqlWithParamsAsync_WithACancelledToken_DoesNotCallTheRuntime()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(
            async () => await client.SqlWithParamsAsync("SELECT $1", new object?[] { 1L }, cts.Token));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(state.Calls, Is.Empty);
        });
    }

    /// <summary>
    /// The token is passed to each call, not only checked between them: whichever call is
    /// waiting for the runtime when the token is cancelled stops, on the client and on the
    /// server. A statement that was created by then is closed.
    /// </summary>
    [TestCaseSource(nameof(PreparedStatementCalls))]
    public async Task SqlWithParamsAsync_CancelledDuringACall_ThrowsAndStopsThatCall(string rpc)
    {
        var state = new ServerState();
        state.Holds[rpc] = true;
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cts = new CancellationTokenSource();

        var pending = client.SqlWithParamsAsync("SELECT $1", new object?[] { 1L }, cts.Token);
        await WaitForAsync(() => state.Calls.Any(call => call.Rpc == rpc));
        Assert.That(pending.IsCompleted, Is.False, "the call is held");
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Timeout));
        var closes = rpc == CreatePreparedStatement ? 0 : 1;
        await WaitForAsync(() => state.CancelledCalls.Contains(rpc) && state.ClosedHandles.Count == closes);

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(state.CancelledCalls, Is.EqualTo(new[] { rpc }), "the runtime saw the call cancelled");
            Assert.That(state.ClosedHandles, Has.Count.EqualTo(closes), "a statement that was created is closed");
            Assert.That(
                state.Calls.Select(call => call.Rpc).Where(PreparedStatementCalls.Contains),
                Is.EqualTo(PreparedStatementCalls.TakeWhile(call => call != rpc).Append(rpc)),
                "no call follows the one that was cancelled");
        });
    }

    /// <summary>
    /// The runtime has answered a call and has not ended it yet. The statement exists by then,
    /// so a cancellation closes it: under the new handle, when the bind answered with one.
    /// </summary>
    [TestCase(CreatePreparedStatementAnswered, false, FirstHandle)]
    [TestCase(DoPutAnswered, true, UpdatedHandle)]
    public async Task SqlWithParamsAsync_CancelledAfterACallWasAnswered_ClosesTheStatement(
        string point, bool newHandle, string expectedClose)
    {
        var state = new ServerState { ReturnUpdatedHandle = newHandle };
        state.Holds[point] = true;
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cts = new CancellationTokenSource();

        var pending = client.SqlWithParamsAsync("SELECT $1", new object?[] { 1L }, cts.Token);
        await WaitForAsync(() => state.Answered.Contains(point));
        // The answer is on its way to the client, and nothing shows when the client has read it.
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.That(pending.IsCompleted, Is.False, "the call is held");
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Timeout));
        await WaitForAsync(() => state.CancelledCalls.Contains(point) && !state.ClosedHandles.IsEmpty);

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(state.ClosedHandles, Is.EqualTo(new[] { expectedClose }));
        });
    }

    /// <summary>
    /// Without the token the client would wait out every retry: 1.5 s, then 3 s, then 4.5 s.
    /// </summary>
    [Test]
    public async Task SqlWithParamsAsync_CancelledWhileWaitingToRetry_ThrowsWithoutRetrying()
    {
        var state = new ServerState();
        state.Failures[CreatePreparedStatement] = new Status(StatusCode.Unavailable, "the runtime is starting");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 3);
        using var cts = new CancellationTokenSource();

        var pending = client.SqlWithParamsAsync("SELECT $1", new object?[] { 1L }, cts.Token);
        await WaitForAsync(() => state.Calls.Any(call => call.Rpc == CreatePreparedStatement));
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Timeout));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(state.Calls.Count(call => call.Rpc == CreatePreparedStatement), Is.EqualTo(1));
        });
    }

    /// <summary>
    /// The token covers starting the query. A caller that passes a timeout for that must not
    /// lose the result when the timeout fires later.
    /// </summary>
    [Test]
    public async Task SqlWithParamsAsync_TokenCancelledAfterItReturns_LeavesTheReaderReadable()
    {
        var state = new ServerState { Batches = 2 };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cts = new CancellationTokenSource();
        using var results = await client.SqlWithParamsAsync("SELECT $1", new object?[] { 1L }, cts.Token).WaitAsync(Timeout);

        cts.Cancel();

        long rows = 0;
        await foreach (var batch in results)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        Assert.That(rows, Is.EqualTo(2));
    }

    /// <summary>
    /// Only the caller's own token makes a cancellation. A call the runtime cancels while that
    /// token is live is a failure, and is reported as one.
    /// </summary>
    [TestCaseSource(nameof(PreparedStatementCalls))]
    public async Task ACallTheRuntimeCancels_WhileTheCallersTokenIsLive_IsASpiceException(string rpc)
    {
        var state = new ServerState();
        state.Failures[rpc] = new Status(StatusCode.Cancelled, "cancelled by the runtime");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cts = new CancellationTokenSource();

        var thrown = Assert.CatchAsync<SpiceException>(
            async () => await client.SqlWithParamsAsync("SELECT $1", new object?[] { 1L }, cts.Token).WaitAsync(Timeout));

        Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Cancelled));
    }

    [Test]
    public async Task SqlAsync_ACallTheRuntimeCancels_WhileTheCallersTokenIsLive_IsASpiceException(
        [Values(GetFlightInfoRpc, DoGetRpc)] string rpc)
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        state.Failures[rpc] = new Status(StatusCode.Cancelled, "cancelled by the runtime");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cts = new CancellationTokenSource();

        var thrown = Assert.CatchAsync<SpiceException>(
            async () => await client.SqlAsync("SELECT 1", cts.Token).WaitAsync(Timeout));

        Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Cancelled));
    }

    [Test]
    public void ParameterizedQueries_RejectNullParameters()
    {
        using var client = new SpiceClientBuilder().Build();

        Assert.Multiple(() =>
        {
            Assert.That(async () => await client.SqlWithParamsAsync("SELECT 1", (object?[])null!), Throws.ArgumentNullException);
            Assert.That(async () => await client.SqlWithParamsAsync("SELECT 1", (IEnumerable<object?>)null!), Throws.ArgumentNullException);
            Assert.That(async () => await client.QueryWithParamsAsync("SELECT 1", (object?[])null!), Throws.ArgumentNullException);
            Assert.That(async () => await client.QueryWithParamsAsync("SELECT 1", (IEnumerable<object?>)null!), Throws.ArgumentNullException);
        });
    }

    // ==================== RefreshDatasetAsync ====================

    [Test]
    public async Task RefreshDatasetAsync_Cancelled_ThrowsAndAbortsTheRequest()
    {
        await using var runtime = await HangingRuntime.StartAsync();
        using var client = new SpiceClientBuilder().WithHttpAddress(runtime.Address).Build();
        using var cts = new CancellationTokenSource();

        var pending = client.RefreshDatasetAsync("taxi_trips", cts.Token);
        Assert.That(await runtime.Received.Task.WaitAsync(Timeout), Is.EqualTo("/v1/datasets/taxi_trips/acceleration/refresh"));
        cts.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Timeout));
        await runtime.Aborted.Task.WaitAsync(Timeout);
        Assert.That(thrown!.CancellationToken, Is.EqualTo(cts.Token));
    }

    [Test]
    public async Task RefreshDatasetAsync_WithOptions_Cancelled_ThrowsAndAbortsTheRequest()
    {
        await using var runtime = await HangingRuntime.StartAsync();
        using var client = new SpiceClientBuilder().WithHttpAddress(runtime.Address).Build();
        using var cts = new CancellationTokenSource();

        var pending = client.RefreshDatasetAsync("taxi_trips", new RefreshOptions().WithRefreshMode(RefreshMode.Append), cts.Token);
        await runtime.Received.Task.WaitAsync(Timeout);
        cts.Cancel();

        Assert.That(async () => await pending.WaitAsync(Timeout), Throws.InstanceOf<OperationCanceledException>());
        await runtime.Aborted.Task.WaitAsync(Timeout);
    }

    [Test]
    public async Task RefreshDatasetAsync_WithACancelledToken_DoesNotSendTheRequest()
    {
        await using var runtime = await HangingRuntime.StartAsync();
        using var client = new SpiceClientBuilder().WithHttpAddress(runtime.Address).Build();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.That(async () => await client.RefreshDatasetAsync("taxi_trips", cts.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(runtime.Received.Task.IsCompleted, Is.False);
    }

    /// <summary>
    /// A loopback HTTP server that accepts a dataset refresh and never answers it. It records
    /// the request, and that the client gave up on it.
    /// </summary>
    private sealed class HangingRuntime : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private HangingRuntime(WebApplication app)
        {
            _app = app;
        }

        /// <summary>Completes with the request path once a refresh arrives.</summary>
        public TaskCompletionSource<string> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the client aborts the request.</summary>
        public TaskCompletionSource Aborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Address => _app.Urls.First();

        public static async Task<HangingRuntime> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0));

            var app = builder.Build();
            var runtime = new HangingRuntime(app);
            app.MapPost("/v1/datasets/{name}/acceleration/refresh", async (HttpContext context) =>
            {
                using var aborted = context.RequestAborted.Register(() => runtime.Aborted.TrySetResult());
                runtime.Received.TrySetResult(context.Request.Path.Value ?? string.Empty);
                await Task.Delay(System.Threading.Timeout.Infinite, context.RequestAborted).ConfigureAwait(false);
            });

            await app.StartAsync().ConfigureAwait(false);
            return runtime;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
