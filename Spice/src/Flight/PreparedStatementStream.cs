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
internal sealed class PreparedStatementStream : IArrowArrayStream
{
    private readonly FlightRecordBatchStreamingCall _call;
    private readonly Func<Task> _closeStatement;
    private bool _disposed;

    internal PreparedStatementStream(FlightRecordBatchStreamingCall call, Schema schema, Func<Task> closeStatement)
    {
        _call = call;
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
        return await _call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false)
            ? _call.ResponseStream.Current
            : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _call.Dispose();

        // Closing the statement is a courtesy to the server. A failure here must not hide the
        // result the caller already has, and the server drops the statement with the session.
        _ = Task.Run(async () =>
        {
            try
            {
                await _closeStatement().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        });
    }
}
