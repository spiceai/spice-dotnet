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

using Grpc.Core;

namespace Spice.Errors;

/// <summary>
/// The one place where an error of the gRPC transport becomes the exception the SDK throws.
/// </summary>
internal static class TransportErrors
{
    /// <summary>
    /// Maps a gRPC status code to the SDK's status. The names match one to one, except that
    /// <c>UNAUTHENTICATED</c> is <see cref="SpiceStatus.FailedToAuthenticate"/>.
    /// </summary>
    internal static SpiceStatus ToSpiceStatus(StatusCode statusCode) => statusCode switch
    {
        StatusCode.Cancelled => SpiceStatus.Cancelled,
        StatusCode.InvalidArgument => SpiceStatus.InvalidArgument,
        StatusCode.DeadlineExceeded => SpiceStatus.DeadlineExceeded,
        StatusCode.NotFound => SpiceStatus.NotFound,
        StatusCode.AlreadyExists => SpiceStatus.AlreadyExists,
        StatusCode.PermissionDenied => SpiceStatus.PermissionDenied,
        StatusCode.Unauthenticated => SpiceStatus.FailedToAuthenticate,
        StatusCode.ResourceExhausted => SpiceStatus.ResourceExhausted,
        StatusCode.FailedPrecondition => SpiceStatus.FailedPrecondition,
        StatusCode.Aborted => SpiceStatus.Aborted,
        StatusCode.OutOfRange => SpiceStatus.OutOfRange,
        StatusCode.Unimplemented => SpiceStatus.Unimplemented,
        StatusCode.Internal => SpiceStatus.Internal,
        StatusCode.Unavailable => SpiceStatus.Unavailable,
        StatusCode.DataLoss => SpiceStatus.DataLoss,
        _ => SpiceStatus.Unknown,
    };

    /// <summary>
    /// Converts a failed gRPC call into the exception the SDK throws for it.
    /// </summary>
    /// <param name="exception">The failure the transport reported</param>
    /// <param name="callToken">The caller's token for the whole call, if any</param>
    /// <param name="readToken">The caller's token for the read or write that failed, if any</param>
    /// <returns>
    /// <see cref="OperationCanceledException"/> when the call ended because one of the caller's
    /// tokens was cancelled, otherwise a <see cref="SpiceException"/> that carries the status,
    /// the message the runtime sent and <paramref name="exception"/> as its inner exception.
    /// </returns>
    internal static Exception ToSdkException(
        RpcException exception, CancellationToken callToken = default, CancellationToken readToken = default)
    {
        var message = string.IsNullOrEmpty(exception.Status.Detail) ? exception.Message : exception.Status.Detail;

        if (exception.StatusCode == StatusCode.Cancelled)
        {
            if (readToken.IsCancellationRequested)
            {
                return new OperationCanceledException(message, exception, readToken);
            }

            if (callToken.IsCancellationRequested)
            {
                return new OperationCanceledException(message, exception, callToken);
            }
        }

        return new SpiceException(ToSpiceStatus(exception.StatusCode), message, exception);
    }
}
