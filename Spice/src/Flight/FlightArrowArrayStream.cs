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
using Grpc.Core;

namespace Spice.Flight;

/// <summary>
/// Presents a Flight <c>DoGet</c> call as an <see cref="IArrowArrayStream"/>, the type every
/// query method of <see cref="SpiceClient"/> returns.
/// </summary>
/// <remarks>
/// Record batches are read from the call one at a time as the caller asks for them; nothing is
/// buffered beyond the batch gRPC is currently delivering. Disposing the stream disposes the
/// call, which cancels it on the runtime when results are still outstanding.
/// </remarks>
internal sealed class FlightArrowArrayStream : IArrowArrayStream
{
    private readonly FlightRecordBatchStreamingCall _call;
    private readonly CancellationTokenSource _callCancellation;
    private readonly Schema _schema;
    private int _disposed;

    private FlightArrowArrayStream(FlightRecordBatchStreamingCall call, CancellationTokenSource callCancellation, Schema schema)
    {
        _call = call;
        _callCancellation = callCancellation;
        _schema = schema;
    }

    /// <summary>
    /// Reads the schema, which is the first message of the call, and returns the stream.
    /// </summary>
    /// <param name="call">The open <c>DoGet</c> call</param>
    /// <param name="callCancellation">The source of the token the call was opened with</param>
    /// <remarks>
    /// The returned stream owns <paramref name="call"/> and <paramref name="callCancellation"/>.
    /// When this throws, they still belong to the caller.
    /// </remarks>
    internal static async Task<FlightArrowArrayStream> OpenAsync(
        FlightRecordBatchStreamingCall call,
        CancellationTokenSource callCancellation)
    {
        var schema = await call.ResponseStream.Schema.ConfigureAwait(false);
        return new FlightArrowArrayStream(call, callCancellation, schema);
    }

    /// <inheritdoc/>
    public Schema Schema
    {
        get
        {
            ThrowIfDisposed();
            return _schema;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Cancelling <paramref name="cancellationToken"/> cancels the call, so the stream cannot be
    /// read again: gRPC cannot give up on one message and keep the rest of the stream.
    /// </remarks>
    public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Apache.Arrow.Flight 22.1.0 reads the next message without the token it is given, so
        // the token is tied to the call here for the length of the read.
        using var registration = cancellationToken.Register(
            static state => ((FlightArrowArrayStream)state!).CancelCall(), this);

        try
        {
            var reader = _call.ResponseStream;
            return await reader.MoveNext(cancellationToken).ConfigureAwait(false) ? reader.Current : null;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The read was cancelled.", ex, cancellationToken);
        }
    }

    private void CancelCall()
    {
        try
        {
            _callCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The stream was disposed while the read was waiting, which cancels the call too.
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Disposing the call cancels it when the runtime has not finished sending results, so
        // the runtime is told to stop instead of streaming into a reader nobody drains.
        try
        {
            _call.ResponseStream.Dispose();
        }
        finally
        {
            try
            {
                _call.Dispose();
            }
            finally
            {
                _callCancellation.Dispose();
            }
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
}
