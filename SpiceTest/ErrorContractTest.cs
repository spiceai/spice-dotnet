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
using Grpc.Core;
using NUnit.Framework;
using Spice;
using Spice.Errors;
using Spice.Flight;
using Spice.Params;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// What a failed query throws. The expected statuses are the gRPC status codes as gRPC defines
/// them (https://grpc.io/docs/guides/status-codes/), which is also the error model of Arrow
/// Flight and Flight SQL: a server reports a failure as one of these codes plus a message.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ErrorContractTest
{
    /// <summary>
    /// Every gRPC status code other than OK, with the SDK status of the same name.
    /// UNAUTHENTICATED is the one the SDK names differently.
    /// </summary>
    private static readonly object[] Statuses =
    {
        new object[] { StatusCode.Cancelled, SpiceStatus.Cancelled },
        new object[] { StatusCode.Unknown, SpiceStatus.Unknown },
        new object[] { StatusCode.InvalidArgument, SpiceStatus.InvalidArgument },
        new object[] { StatusCode.DeadlineExceeded, SpiceStatus.DeadlineExceeded },
        new object[] { StatusCode.NotFound, SpiceStatus.NotFound },
        new object[] { StatusCode.AlreadyExists, SpiceStatus.AlreadyExists },
        new object[] { StatusCode.PermissionDenied, SpiceStatus.PermissionDenied },
        new object[] { StatusCode.ResourceExhausted, SpiceStatus.ResourceExhausted },
        new object[] { StatusCode.FailedPrecondition, SpiceStatus.FailedPrecondition },
        new object[] { StatusCode.Aborted, SpiceStatus.Aborted },
        new object[] { StatusCode.OutOfRange, SpiceStatus.OutOfRange },
        new object[] { StatusCode.Unimplemented, SpiceStatus.Unimplemented },
        new object[] { StatusCode.Internal, SpiceStatus.Internal },
        new object[] { StatusCode.Unavailable, SpiceStatus.Unavailable },
        new object[] { StatusCode.DataLoss, SpiceStatus.DataLoss },
        new object[] { StatusCode.Unauthenticated, SpiceStatus.FailedToAuthenticate },
    };

    private static readonly string[] StagesAfterCreate = { DoPutRpc, GetFlightInfoRpc, DoGetRpc };

    private static SpiceClient ClientFor(Microsoft.AspNetCore.Builder.WebApplication app, int maxRetries = 0) =>
        new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(maxRetries).Build();

    private static void AssertCarries(SpiceException? thrown, SpiceStatus status, StatusCode transportStatus, string message)
    {
        Assert.That(thrown, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(status));
            Assert.That(thrown.Message, Is.EqualTo(message));
            Assert.That(thrown.InnerException, Is.InstanceOf<RpcException>());
            Assert.That((thrown.InnerException as RpcException)?.StatusCode, Is.EqualTo(transportStatus));
        });
    }

    [Test]
    public void TheTable_CoversEveryStatusCodeButOk()
    {
        var covered = Statuses.Select(row => (StatusCode)((object[])row)[0]).ToArray();
        var defined = Enum.GetValues<StatusCode>().Where(code => code != StatusCode.OK).ToArray();

        Assert.That(covered, Is.EquivalentTo(defined));
    }

    [TestCaseSource(nameof(Statuses))]
    public void EachStatusCode_MapsToTheStatusOfTheSameName(StatusCode transportStatus, SpiceStatus expected)
    {
        Assert.That(TransportErrors.ToSpiceStatus(transportStatus), Is.EqualTo(expected));
    }

    [Test]
    public void AStatusCodeGrpcDoesNotDefine_IsUnknown()
    {
        // gRPC: a status code a client does not recognise is treated as UNKNOWN.
        Assert.That(TransportErrors.ToSpiceStatus((StatusCode)99), Is.EqualTo(SpiceStatus.Unknown));
    }

    [TestCaseSource(nameof(Statuses))]
    public async Task SqlAsync_WhenTheRuntimeFails_ThrowsItsStatusAndMessage(StatusCode transportStatus, SpiceStatus expected)
    {
        var message = $"the runtime reports {transportStatus}";
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(transportStatus, message);
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));

        AssertCarries(thrown, expected, transportStatus, message);
    }

    [TestCaseSource(nameof(Statuses))]
    public async Task SqlWithParamsAsync_WhenTheRuntimeFails_ThrowsItsStatusAndMessage(StatusCode transportStatus, SpiceStatus expected)
    {
        var message = $"the runtime reports {transportStatus}";
        var state = new ServerState();
        state.Failures[CreatePreparedStatement] = new Status(transportStatus, message);
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        AssertCarries(thrown, expected, transportStatus, message);
    }

    [TestCaseSource(nameof(StagesAfterCreate))]
    public async Task SqlWithParamsAsync_WhenALaterStepFails_ThrowsAndClosesTheStatement(string failingCall)
    {
        var state = new ServerState();
        state.Failures[failingCall] = new Status(StatusCode.InvalidArgument, $"{failingCall} was refused");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        AssertCarries(thrown, SpiceStatus.InvalidArgument, StatusCode.InvalidArgument, $"{failingCall} was refused");
        await WaitForAsync(() => !state.ClosedHandles.IsEmpty);
        Assert.That(state.ClosedHandles, Has.Count.EqualTo(1));
    }

    // The runtime has answered with the statement, and the call fails before it is over. The
    // statement exists on the runtime by then, so it is closed.
    [Test]
    public async Task SqlWithParamsAsync_WhenCreatingTheStatementFailsAfterItsAnswer_ClosesTheStatement()
    {
        var state = new ServerState();
        state.Failures[CreatePreparedStatementAnswered] = new Status(StatusCode.Unavailable, "connection lost");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "connection lost");
        await WaitForAsync(() => !state.ClosedHandles.IsEmpty);
        Assert.That(state.ClosedHandles, Is.EqualTo(new[] { FirstHandle }));
    }

    // A runtime may answer the bind with a new handle, and the first one is then no longer
    // valid. A bind that fails after that answer closes the statement under the new handle.
    [Test]
    public async Task SqlWithParamsAsync_WhenTheBindFailsAfterANewHandle_ClosesTheStatementUnderTheNewHandle()
    {
        var state = new ServerState { ReturnUpdatedHandle = true };
        state.Failures[DoPutAnswered] = new Status(StatusCode.Unavailable, "connection lost");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "connection lost");
        await WaitForAsync(() => !state.ClosedHandles.IsEmpty);
        Assert.That(state.ClosedHandles, Is.EqualTo(new[] { UpdatedHandle }));
    }

    [Test]
    public async Task SqlAsync_WhenTheStreamBreaksWhileItIsRead_ThrowsFromTheRead()
    {
        var state = new ServerState
        {
            Result = ResultKind.Fixed,
            FailAfterFirstBatch = new Status(StatusCode.DataLoss, "stream broke after one batch"),
        };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        using var reader = await client.SqlAsync("SELECT 1");
        using (var first = await reader.ReadNextRecordBatchAsync())
        {
            Assert.That(first!.Length, Is.EqualTo(1));
        }

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await reader.ReadNextRecordBatchAsync());

        AssertCarries(thrown, SpiceStatus.DataLoss, StatusCode.DataLoss, "stream broke after one batch");
    }

    [Test]
    public async Task SqlWithParamsAsync_WhenTheStreamBreaksWhileItIsRead_ThrowsFromTheRead()
    {
        var state = new ServerState
        {
            FailAfterFirstBatch = new Status(StatusCode.DataLoss, "stream broke after one batch"),
        };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        using var stream = await client.SqlWithParamsAsync("SELECT $1", 7L);
        using (var first = await stream!.ReadNextRecordBatchAsync())
        {
            Assert.That(((Int64Array)first!.Column(0)).GetValue(0), Is.EqualTo(7L));
        }

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await stream.ReadNextRecordBatchAsync());

        AssertCarries(thrown, SpiceStatus.DataLoss, StatusCode.DataLoss, "stream broke after one batch");
    }

    [Test]
    public async Task SqlWithParamsAsync_ReadWithACancelledToken_ThrowsOperationCanceled()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        using var stream = await client.SqlWithParamsAsync("SELECT $1", 7L);

        var thrown = Assert.CatchAsync<OperationCanceledException>(
            async () => await stream!.ReadNextRecordBatchAsync(cancellation.Token));
        Assert.That(thrown, Is.Not.InstanceOf<SpiceException>());
    }

    [Test]
    public async Task SqlWithParamsAsync_CancelledWhileAReadIsWaiting_ThrowsOperationCanceled()
    {
        var state = new ServerState { HoldAfterFirstBatch = true };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();

        using var stream = await client.SqlWithParamsAsync("SELECT $1", 7L);
        using (await stream!.ReadNextRecordBatchAsync(cancellation.Token))
        {
        }

        var waiting = stream.ReadNextRecordBatchAsync(cancellation.Token).AsTask();
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));

        var thrown = Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.CancellationToken, Is.EqualTo(cancellation.Token));
            Assert.That(thrown.InnerException, Is.InstanceOf<RpcException>());
        });
    }

    // Disposing the stream on one thread while a read waits on another leaves the read's
    // registration in place for a moment. A token cancelled in that moment must not throw.
    [Test]
    public async Task SqlWithParamsAsync_DisposedWhileAReadIsWaiting_ThenCancelled_DoesNotThrowIntoTheCanceller()
    {
        var state = new ServerState { HoldAfterFirstBatch = true };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        for (var attempt = 0; attempt < 25; attempt++)
        {
            using var cancellation = new CancellationTokenSource();
            var stream = await client.SqlWithParamsAsync("SELECT $1", 7L);
            using (await stream!.ReadNextRecordBatchAsync(cancellation.Token))
            {
            }

            var waiting = stream.ReadNextRecordBatchAsync(cancellation.Token).AsTask();
            stream.Dispose();
            Assert.DoesNotThrow(cancellation.Cancel, $"attempt {attempt}");
            Assert.That(async () => await waiting, Throws.Exception, $"attempt {attempt}");
        }
    }

    [Test]
    public void TheCancelCallback_DoesNotThrow_OnceTheCallIsDisposed()
    {
        var callCancellation = new CancellationTokenSource();
        callCancellation.Dispose();

        Assert.DoesNotThrow(() => Spice.Query.QueryResultReader.CancelCall(callCancellation));
    }

    // Closing a prepared statement is a courtesy. A runtime that never answers the close must
    // not hold back the error of the query, and the close must end on its own.
    [Test]
    public async Task ARuntimeThatNeverAnswersTheClose_DoesNotHoldBackTheError()
    {
        var state = new ServerState { HoldClose = true };
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.InvalidArgument, "bad query");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        // A TimeoutException here means the query waited for the close.
        var thrown = Assert.CatchAsync(async () =>
            await client.SqlWithParamsAsync("SELECT $1", 1L).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.That(thrown, Is.InstanceOf<SpiceException>());
        AssertCarries((SpiceException)thrown!, SpiceStatus.InvalidArgument, StatusCode.InvalidArgument, "bad query");
    }

    // A runtime that refuses the bind ends the call while the parameters may still be on their
    // way. Whichever the client notices first, the status is the one the runtime answered with.
    [Test]
    public async Task ARefusedBind_ReportsTheRuntimesStatus_EveryTime()
    {
        const int workers = 16;
        const int attemptsEach = 50;
        var state = new ServerState();
        state.Failures[DoPutRpc] = new Status(StatusCode.InvalidArgument, "DoPut was refused");
        await using var app = await StartServerAsync(state);

        var others = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            for (var attempt = 0; attempt < attemptsEach; attempt++)
            {
                // A new client each time: the refusal then also meets a connection that is new.
                using var client = ClientFor(app);
                try
                {
                    using var result = await client.SqlWithParamsAsync("SELECT $1", 7L);
                    others.Enqueue("no failure");
                }
                catch (SpiceException e) when (e.Status == SpiceStatus.InvalidArgument && e.Message == "DoPut was refused")
                {
                }
                catch (Exception e)
                {
                    others.Enqueue(e.ToString());
                }
            }
        })));

        Assert.That(
            others,
            Is.Empty,
            $"{others.Count} of {workers * attemptsEach} refused binds reported something else; the first: {others.FirstOrDefault()}");
    }

    // The close of a prepared statement runs in the background. A client that is disposed
    // while one is still on its way must let it go out first, or the statement stays open on
    // the runtime.
    [Test]
    public async Task AClientDisposedRightAfterAFailedQuery_StillClosesTheStatement()
    {
        const int attempts = 40;
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.InvalidArgument, "bad sql");
        await using var app = await StartServerAsync(state);

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var client = ClientFor(app);
            Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 7L));
            client.Dispose();
        }

        await WaitForAsync(() => state.ClosedHandles.Count == attempts);
        Assert.That(state.ClosedHandles, Has.Count.EqualTo(attempts));
    }

    [Test]
    public async Task AClientDisposedRightAfterItsResult_StillClosesTheStatement()
    {
        const int attempts = 40;
        var state = new ServerState();
        await using var app = await StartServerAsync(state);

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var client = ClientFor(app);
            var result = await client.SqlWithParamsAsync("SELECT $1", 7L);
            result.Dispose();
            client.Dispose();
        }

        await WaitForAsync(() => state.ClosedHandles.Count == attempts);
        Assert.That(state.ClosedHandles, Has.Count.EqualTo(attempts));
    }

    [Test]
    public async Task ARuntimeThatNeverAnswersTheClose_DoesNotHoldADisposeForLong()
    {
        var state = new ServerState { HoldClose = true };
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.InvalidArgument, "bad sql");
        await using var app = await StartServerAsync(state);
        var client = new SpiceFlightClient(app.Urls.First(), 0, null, null, null, useTls: false)
        {
            CloseDrainTimeout = TimeSpan.FromMilliseconds(300),
        };
        using var parameters = ParameterBatch.CreateParameterBatch(new object?[] { 1L });
        Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", parameters));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        client.Dispose();

        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
    }

    [Test]
    public void TheCloseOfAPreparedStatement_IsBounded()
    {
        Assert.That(Spice.Flight.SpiceFlightClient.CloseStatementTimeout, Is.GreaterThan(TimeSpan.Zero));
        Assert.That(Spice.Flight.SpiceFlightClient.CloseStatementTimeout, Is.LessThanOrEqualTo(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task SqlWithParamsAsync_WithANullParameterArray_ThrowsArgumentNull()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        Assert.That(() => client.SqlWithParamsAsync("SELECT $1", null!), Throws.ArgumentNullException);
        Assert.That(state.Calls, Is.Empty);
    }

    [Test]
    public async Task SqlAsync_ReadWithACancelledToken_ThrowsOperationCanceled()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        using var reader = await client.SqlAsync("SELECT 1");

        var thrown = Assert.CatchAsync<OperationCanceledException>(
            async () => await reader.ReadNextRecordBatchAsync(cancellation.Token));
        Assert.That(thrown, Is.Not.InstanceOf<SpiceException>());
    }

    // The reader of the Flight library looks at the token of a read only until the first batch
    // has arrived, so a caller that cancels later keeps receiving batches. The stream SqlAsync
    // returns must stop.
    [Test]
    public async Task SqlAsync_StopsReading_OnceTheTokenIsCancelled()
    {
        var state = new ServerState { Result = ResultKind.Fixed, Batches = 50 };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();

        using var result = await client.SqlAsync("SELECT 1");
        var batches = 0;
        Assert.CatchAsync<OperationCanceledException>(async () =>
        {
            await foreach (var batch in result.WithCancellation(cancellation.Token))
            {
                batch.Dispose();
                batches++;
                cancellation.Cancel();
            }
        });

        Assert.That(batches, Is.EqualTo(1));
    }

    [Test]
    public async Task SqlAsync_CancelledWhileAReadIsWaiting_ThrowsOperationCanceled()
    {
        var state = new ServerState { Result = ResultKind.Fixed, HoldAfterFirstBatch = true };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();

        using var result = await client.SqlAsync("SELECT 1");
        var reading = Task.Run(async () =>
        {
            await foreach (var batch in result.WithCancellation(cancellation.Token))
            {
                batch.Dispose();
                cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
            }
        });

        var thrown = Assert.CatchAsync<OperationCanceledException>(
            async () => await reading.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(thrown!.CancellationToken, Is.EqualTo(cancellation.Token));
    }

    // A result stream that ends before its schema is a failure of the runtime, so it surfaces
    // as the SDK's exception and not as the Flight library's.
    [Test]
    public async Task AResultStreamWithoutASchema_IsAnInternalError_OnBothPaths()
    {
        var state = new ServerState { EmptyResultStream = true };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var plain = Assert.ThrowsAsync<SpiceException>(async () =>
        {
            using var result = await client.SqlAsync("SELECT 1");
            await foreach (var batch in result)
            {
                batch.Dispose();
            }
        });
        var parameterized = Assert.ThrowsAsync<SpiceException>(async () =>
        {
            using var result = await client.SqlWithParamsAsync("SELECT $1", 7L);
        });

        Assert.Multiple(() =>
        {
            Assert.That(plain!.Status, Is.EqualTo(SpiceStatus.Internal));
            Assert.That(parameterized!.Status, Is.EqualTo(SpiceStatus.Internal));
        });
    }

    [Test]
    public async Task ACallTheRuntimeCancels_IsASpiceException()
    {
        // Nothing on the caller's side was cancelled, so this is a failure and not a cancellation.
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.Cancelled, "cancelled by the runtime");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));

        AssertCarries(thrown, SpiceStatus.Cancelled, StatusCode.Cancelled, "cancelled by the runtime");
    }

    [Test]
    public async Task AnUnavailableRuntime_IsRetried_ThenThrown()
    {
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.Unavailable, "try again");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 1);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "try again");
        Assert.That(state.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AnUnavailableRuntime_IsRetried_ThenThrown_ForAParameterizedQuery()
    {
        var state = new ServerState();
        state.Failures[CreatePreparedStatement] = new Status(StatusCode.Unavailable, "try again");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 1);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "try again");
        Assert.That(state.Calls.Count(c => c.Rpc == CreatePreparedStatement), Is.EqualTo(2));
    }

    // Fetching the result is the step in which a runtime runs the statement. When it fails,
    // the status does not say whether the statement ran, so the SDK must not send it again:
    // a statement that changes data would change it twice.
    [Test]
    public async Task AFailedFetchOfTheResult_IsNotRepeated()
    {
        var state = new ServerState();
        state.Failures[DoGetRpc] = new Status(StatusCode.Unavailable, "connection lost");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 2);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("INSERT INTO t VALUES (1)"));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "connection lost");
        Assert.Multiple(() =>
        {
            Assert.That(state.Calls.Count(c => c.Rpc == DoGetRpc), Is.EqualTo(1));
            Assert.That(state.Calls.Count(c => c.Rpc == GetFlightInfoRpc), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AFailedFetchOfTheResult_IsNotRepeated_ForAParameterizedQuery()
    {
        var state = new ServerState();
        state.Failures[DoGetRpc] = new Status(StatusCode.Unavailable, "connection lost");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 2);

        var thrown = Assert.ThrowsAsync<SpiceException>(
            async () => await client.SqlWithParamsAsync("INSERT INTO t VALUES ($1)", 1L));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "connection lost");
        await WaitForAsync(() => !state.ClosedHandles.IsEmpty);
        Assert.Multiple(() =>
        {
            Assert.That(state.Calls.Count(c => c.Rpc == DoGetRpc), Is.EqualTo(1));
            Assert.That(state.Calls.Count(c => c.Rpc == CreatePreparedStatement), Is.EqualTo(1));
            Assert.That(state.Calls.Count(c => c.Rpc == DoPutRpc), Is.EqualTo(1));
            Assert.That(state.Calls.Count(c => c.Rpc == GetFlightInfoRpc), Is.EqualTo(1));
            Assert.That(state.ClosedHandles, Has.Count.EqualTo(1));
        });
    }

    // The steps before the fetch do not run the statement, and are repeated.
    [TestCase(DoPutRpc)]
    [TestCase(GetFlightInfoRpc)]
    public async Task AStepBeforeTheFetch_IsRepeated_ForAParameterizedQuery(string failingCall)
    {
        var state = new ServerState();
        state.Failures[failingCall] = new Status(StatusCode.Unavailable, "try again");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 1);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        AssertCarries(thrown, SpiceStatus.Unavailable, StatusCode.Unavailable, "try again");
        Assert.Multiple(() =>
        {
            Assert.That(state.Calls.Count(c => c.Rpc == failingCall), Is.EqualTo(2));
            Assert.That(state.Calls.Count(c => c.Rpc == DoGetRpc), Is.Zero);
        });
    }

    // A repeat starts again from creating the statement: the statement and the values of
    // its parameters go to the runtime once more.
    [Test]
    public async Task ARepeatedStep_SendsTheStatementAndItsParametersAgain()
    {
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.Unavailable, "try again");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 1);

        Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        Assert.Multiple(() =>
        {
            Assert.That(state.Queries, Is.EqualTo(TheStatementTwice));
            Assert.That(state.Calls.Count(c => c.Rpc == CreatePreparedStatement), Is.EqualTo(2));
            Assert.That(state.Calls.Count(c => c.Rpc == DoPutRpc), Is.EqualTo(2));
        });
    }

    private static readonly string[] TheStatementTwice = { "SELECT $1", "SELECT $1" };

    [Test]
    public async Task ARejectedQuery_IsNotRetried()
    {
        var state = new ServerState();
        state.Failures[GetFlightInfoRpc] = new Status(StatusCode.InvalidArgument, "bad sql");
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 2);

        Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELEC 1"));

        Assert.That(state.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public void AnUnreachableRuntime_IsUnavailable_OnBothPaths()
    {
        // Nothing listens on port 1. gRPC: a connection that cannot be made is UNAVAILABLE.
        using var client = new SpiceClientBuilder().WithFlightAddress("grpc://127.0.0.1:1").WithMaxRetries(0).Build();

        var plain = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));
        var parameterized = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        Assert.Multiple(() =>
        {
            Assert.That(plain!.Status, Is.EqualTo(SpiceStatus.Unavailable));
            Assert.That(plain.InnerException, Is.InstanceOf<RpcException>());
            Assert.That(parameterized!.Status, Is.EqualTo(SpiceStatus.Unavailable));
            Assert.That(parameterized.InnerException, Is.InstanceOf<RpcException>());
        });
    }

    [Test]
    public async Task AnAnswerWithoutAnEndpoint_IsAnInternalError_OnBothPaths()
    {
        var state = new ServerState { NoEndpoints = true };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 1);

        var plain = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));
        var parameterized = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        Assert.Multiple(() =>
        {
            Assert.That(plain!.Status, Is.EqualTo(SpiceStatus.Internal));
            Assert.That(parameterized!.Status, Is.EqualTo(SpiceStatus.Internal));
            // The runtime answered, so asking again would not help: neither call is repeated.
            Assert.That(state.Calls.Count(c => c.Rpc == GetFlightInfoRpc), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task APreparedStatementResultTheSdkCannotRead_IsAnInternalError()
    {
        var state = new ServerState { MalformedCreateResult = true };
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app, maxRetries: 1);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.SqlWithParamsAsync("SELECT $1", 1L));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Internal));
            Assert.That(thrown.InnerException, Is.InstanceOf<Google.Protobuf.InvalidProtocolBufferException>());
            Assert.That(state.Queries, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task AnAsyncQueryTheRuntimeRefuses_IsASpiceException()
    {
        // The test server has no async-query actions and answers them with UNIMPLEMENTED.
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);

        var thrown = Assert.ThrowsAsync<SpiceException>(async () => await client.QueryAsync("SELECT 1"));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Unimplemented));
            Assert.That(thrown.InnerException, Is.InstanceOf<RpcException>());
        });
    }

    [Test]
    public async Task AnAsyncQuerySubmittedWithACancelledToken_ThrowsOperationCanceled()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = ClientFor(app);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.CatchAsync<OperationCanceledException>(async () => await client.QueryAsync("SELECT 1", cancellation.Token));
    }

    [Test]
    public void InvalidArguments_AreArgumentExceptions()
    {
        using var client = new SpiceClientBuilder().WithFlightAddress("grpc://127.0.0.1:1").WithMaxRetries(0).Build();

        Assert.Multiple(() =>
        {
            Assert.That(async () => await client.SqlAsync(string.Empty), Throws.InstanceOf<ArgumentException>());
            Assert.That(async () => await client.SqlWithParamsAsync(string.Empty), Throws.InstanceOf<ArgumentException>());
            Assert.That(
                async () => await client.SqlWithParamsAsync("SELECT $1", new object()),
                Throws.InstanceOf<ArgumentException>());
        });
    }

    [Test]
    public void SpiceException_KeepsItsStatusMessageAndCause()
    {
        var cause = new InvalidOperationException("cause");

        var withCause = new SpiceException(SpiceStatus.NotFound, "no such table", cause);
        var withoutCause = new SpiceException(SpiceStatus.Unavailable, "try later");

        Assert.Multiple(() =>
        {
            Assert.That(withCause.Status, Is.EqualTo(SpiceStatus.NotFound));
            Assert.That(withCause.Message, Is.EqualTo("no such table"));
            Assert.That(withCause.InnerException, Is.SameAs(cause));
            Assert.That(withoutCause.Status, Is.EqualTo(SpiceStatus.Unavailable));
            Assert.That(withoutCause.Message, Is.EqualTo("try later"));
            Assert.That(withoutCause.InnerException, Is.Null);
        });
    }
}
