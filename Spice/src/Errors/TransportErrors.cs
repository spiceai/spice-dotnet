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

using System.Net;
using Grpc.Core;

namespace Spice.Errors;

/// <summary>
/// The one place where an error of a transport, gRPC or HTTP, becomes the exception the SDK
/// throws.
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
    /// Maps the HTTP status of a failed response to the SDK's status, so that a failure reads
    /// the same whether the call went over HTTP or over Flight.
    /// </summary>
    /// <remarks>
    /// The pairs are the ones <c>google.rpc.Code</c> documents for each status code (400, 401,
    /// 403, 404, 429, 499, 500, 501, 503, 504), plus 502 from gRPC's HTTP to gRPC status mapping.
    /// 409 is what the runtime's HTTP API answers where its Flight API answers
    /// <c>FAILED_PRECONDITION</c>; 408 is the runtime giving up on a request it could not serve
    /// in time, and 422 a request it could read but not process. Any other status code is
    /// <see cref="SpiceStatus.Unknown"/>.
    /// </remarks>
    internal static SpiceStatus ToSpiceStatus(HttpStatusCode statusCode) => (int)statusCode switch
    {
        400 => SpiceStatus.InvalidArgument,
        401 => SpiceStatus.FailedToAuthenticate,
        403 => SpiceStatus.PermissionDenied,
        404 => SpiceStatus.NotFound,
        408 => SpiceStatus.DeadlineExceeded,
        409 => SpiceStatus.FailedPrecondition,
        422 => SpiceStatus.InvalidArgument,
        429 => SpiceStatus.ResourceExhausted,
        499 => SpiceStatus.Cancelled,
        500 => SpiceStatus.Internal,
        501 => SpiceStatus.Unimplemented,
        502 => SpiceStatus.Unavailable,
        503 => SpiceStatus.Unavailable,
        504 => SpiceStatus.DeadlineExceeded,
        _ => SpiceStatus.Unknown,
    };

    /// <summary>
    /// Creates the exception the SDK throws for an HTTP response that reports a failure.
    /// </summary>
    /// <param name="statusCode">The status the runtime answered with</param>
    /// <param name="message">What failed, including what the runtime said about it</param>
    internal static SpiceException FromHttpStatus(HttpStatusCode statusCode, string message) =>
        new SpiceException(ToSpiceStatus(statusCode), message);

    /// <summary>
    /// Converts a failure to send an HTTP request, or to read its response, into the exception
    /// the SDK throws for it.
    /// </summary>
    /// <param name="exception">The failure the HTTP client reported</param>
    /// <param name="callToken">The caller's token for the call</param>
    /// <returns>
    /// <see cref="OperationCanceledException"/> carrying the caller's token when that token was
    /// cancelled; a <see cref="SpiceException"/> with <see cref="SpiceStatus.DeadlineExceeded"/>
    /// when the request timed out, or with <see cref="SpiceStatus.Unavailable"/> when no answer
    /// could be had from the runtime; and null when <paramref name="exception"/> is not a failure
    /// of the transport, or already is the exception to throw.
    /// </returns>
    internal static Exception? FromHttpFailure(Exception exception, CancellationToken callToken)
    {
        switch (exception)
        {
            case OperationCanceledException cancelled when callToken.IsCancellationRequested:
                return cancelled.CancellationToken == callToken
                    ? null
                    : new OperationCanceledException(cancelled.Message, cancelled, callToken);

            // The HTTP client reports its own timeout as a cancellation the caller did not ask for.
            case OperationCanceledException timedOut:
                return new SpiceException(
                    SpiceStatus.DeadlineExceeded,
                    $"The runtime did not answer in time. {timedOut.Message}",
                    timedOut);

            case HttpRequestException or IOException:
                // The outer message of a TLS failure only points at the inner one, which says why.
                var inner = exception.InnerException?.Message;
                var message = string.IsNullOrEmpty(inner) || exception.Message.StartsWith(inner!, StringComparison.Ordinal)
                    ? exception.Message
                    : $"{exception.Message} {inner}";
                return new SpiceException(SpiceStatus.Unavailable, message, exception);

            default:
                return null;
        }
    }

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
