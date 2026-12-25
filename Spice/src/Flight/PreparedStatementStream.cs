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

namespace Spice.Flight;

/// <summary>
/// The result of a parameterized query: the record batches of a Flight stream, exposed as an
/// <see cref="IArrowArrayStream"/>. Disposing it ends the stream and closes the prepared
/// statement on the server.
/// </summary>
/// <remarks>
/// Cancelling the token of a read cancels the call, so the stream cannot be read further.
/// </remarks>
internal sealed class PreparedStatementStream : IArrowArrayStream
{
    private readonly FlightRecordBatchStreamingCall _call;
    private readonly CancellationTokenSource _callCancellation;
    private readonly Action _closeStatement;
    private bool _disposed;

    /// <param name="call">The call that streams the result</param>
    /// <param name="callCancellation">The source of the token the call was started with</param>
    /// <param name="schema">The schema of the result</param>
    /// <param name="closeStatement">Starts closing the prepared statement on the server, and does not wait for it</param>
    internal PreparedStatementStream(
        FlightRecordBatchStreamingCall call, CancellationTokenSource callCancellation, Schema schema,
        Action closeStatement)
    {
        _call = call;
        _callCancellation = callCancellation;
        Schema = schema;
        _closeStatement = closeStatement;
    }

    public Schema Schema { get; }

    public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
        cancellationToken.ThrowIfCancellationRequested();

        // The Flight reader does not watch the token while it waits for the next batch, so a
        // cancelled token ends the read by cancelling the call.
        using var registration = cancellationToken.Register(CancelCall, _callCancellation);
        try
        {
            return await _call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false)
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _call.Dispose();
        _callCancellation.Dispose();
        _closeStatement();
    }
}
