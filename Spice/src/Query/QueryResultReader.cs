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
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Ipc;

namespace Spice.Query;

/// <summary>
/// Reads the result of a query: its schema, and its record batches. <see cref="SpiceClient.SqlAsync"/>
/// and <see cref="SpiceClient.SqlWithParamsAsync(string, object[])"/> return it over a result
/// that arrives from the runtime as it is read, and <see cref="AsyncQuery.GetResultsAsync"/>
/// over a result that has already been fetched.
/// </summary>
/// <remarks>
/// <para>
/// Read it with <c>await foreach</c>, or call <see cref="ReadNextRecordBatchAsync"/> until it
/// returns null. It is also an <see cref="IArrowArrayStream"/>, for code written against Arrow.
/// Each batch belongs to the caller, who disposes it.
/// </para>
/// <para>
/// A read that fails throws <see cref="Spice.Errors.SpiceException"/>. Cancelling the token of a
/// read throws <see cref="OperationCanceledException"/>, and when the read was waiting for the
/// runtime it also ends the result: it cannot be read further.
/// </para>
/// <para>
/// Dispose the reader when done with it. That ends the query on the runtime if it is still
/// running, and for a parameterized query closes its prepared statement. For the result of an
/// asynchronous query it releases the batches that were not read.
/// </para>
/// </remarks>
public sealed class QueryResultReader : IArrowArrayStream, IAsyncEnumerable<RecordBatch>
{
    private readonly FlightRecordBatchStreamingCall? _call;
    private readonly CancellationTokenSource? _callCancellation;
    private readonly Action? _onDispose;
    private readonly Queue<RecordBatch>? _fetched;
    private int _disposed;

    /// <param name="call">The call that streams the result</param>
    /// <param name="callCancellation">The source of the token the call was started with</param>
    /// <param name="schema">The schema of the result</param>
    /// <param name="onDispose">Runs once when the stream is disposed, and must not block</param>
    internal QueryResultReader(
        FlightRecordBatchStreamingCall call, CancellationTokenSource callCancellation, Schema schema,
        Action? onDispose = null)
    {
        _call = call;
        _callCancellation = callCancellation;
        Schema = schema;
        _onDispose = onDispose;
    }

    /// <param name="schema">The schema of the result</param>
    /// <param name="batches">The whole result, already fetched; the reader takes ownership of the batches</param>
    internal QueryResultReader(Schema schema, IEnumerable<RecordBatch> batches)
    {
        Schema = schema;
        _fetched = new Queue<RecordBatch>(batches);
    }

    /// <summary>
    /// The schema of the result. It is known before the first batch is read, and for a result
    /// with no rows.
    /// </summary>
    public Schema Schema { get; }

    /// <summary>
    /// Reads the next record batch of the result.
    /// </summary>
    /// <param name="cancellationToken">Cancels this read, which ends the stream</param>
    /// <returns>The next batch, or null when the result has been read to its end</returns>
    /// <exception cref="Spice.Errors.SpiceException">Thrown when the stream breaks before its end</exception>
    /// <exception cref="System.OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled</exception>
    /// <exception cref="System.ObjectDisposedException">Thrown when the stream has been disposed</exception>
    public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (_fetched != null)
        {
            // Dispose releases what is left under the same lock, so a batch is handed out or
            // released, never both.
            lock (_fetched)
            {
                ThrowIfDisposed();
                return _fetched.Count > 0 ? _fetched.Dequeue() : null;
            }
        }

        // The Flight reader does not watch the token while it waits for the next batch, so a
        // cancelled token ends the read by cancelling the call.
        using var registration = cancellationToken.Register(CancelCall, _callCancellation);
        try
        {
            return await _call!.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false)
                ? _call.ResponseStream.Current
                : null;
        }
        catch (OperationCanceledException ex) when (
            cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            // Report the caller's token, not the one the call was started with.
            throw new OperationCanceledException(ex.Message, ex.InnerException, cancellationToken);
        }
    }

    private void ThrowIfDisposed()
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
#else
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(GetType().FullName);
#endif
    }

    /// <summary>
    /// Reads the batches of the result one by one, for <c>await foreach</c>. Enumerating reads
    /// the stream itself, so a result can be enumerated once.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read that is under way, which ends the stream</param>
    public async IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        while (await ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false) is { } batch)
        {
            yield return batch;
        }
    }

    /// <summary>
    /// Cancels the call when the token of a read is cancelled. The token can fire after the
    /// stream was disposed on another thread, while the read's registration is still in place:
    /// the call is over by then, and the callback must not throw into whoever cancelled.
    /// </summary>
    internal static void CancelCall(object? callCancellation)
    {
        try
        {
            ((CancellationTokenSource)callCancellation!).Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Ends the stream. A query that is still running on the runtime is cancelled, and the
    /// prepared statement of a parameterized query is closed. The batches of an asynchronous
    /// query's result that were not read are released.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_fetched != null)
        {
            lock (_fetched)
            {
                while (_fetched.Count > 0)
                {
                    _fetched.Dequeue().Dispose();
                }
            }
        }

        _call?.Dispose();
        _callCancellation?.Dispose();
        _onDispose?.Invoke();
    }
}
