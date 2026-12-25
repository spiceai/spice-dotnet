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

namespace Spice.Errors;

/// <summary>
/// Why a call to Spice failed. Apart from <see cref="FailedToAuthenticate"/>, each value has the
/// name and the meaning of the gRPC status code that the runtime, or the connection to it,
/// reported.
/// </summary>
public enum SpiceStatus
{
    /// <summary>
    /// The runtime did not accept the credentials (gRPC <c>UNAUTHENTICATED</c>), or the sign-in
    /// handshake with Spice Cloud did not complete.
    /// </summary>
    FailedToAuthenticate,

    /// <summary>
    /// The failure has no more specific status (gRPC <c>UNKNOWN</c>).
    /// </summary>
    Unknown,

    /// <summary>
    /// The call was cancelled by something other than the caller's <see cref="System.Threading.CancellationToken"/>,
    /// for example by the runtime (gRPC <c>CANCELLED</c>). Cancelling through a token throws
    /// <see cref="System.OperationCanceledException"/> instead.
    /// </summary>
    Cancelled,

    /// <summary>
    /// The runtime rejected the request itself: invalid SQL, an unknown table or column, or a
    /// parameter that does not fit the statement (gRPC <c>INVALID_ARGUMENT</c>).
    /// </summary>
    InvalidArgument,

    /// <summary>
    /// The call did not finish before its deadline (gRPC <c>DEADLINE_EXCEEDED</c>).
    /// </summary>
    DeadlineExceeded,

    /// <summary>
    /// Something the request named does not exist (gRPC <c>NOT_FOUND</c>).
    /// </summary>
    NotFound,

    /// <summary>
    /// Something the request tried to create already exists (gRPC <c>ALREADY_EXISTS</c>).
    /// </summary>
    AlreadyExists,

    /// <summary>
    /// The credentials are valid but do not allow this operation (gRPC <c>PERMISSION_DENIED</c>).
    /// </summary>
    PermissionDenied,

    /// <summary>
    /// A limit was exceeded: a quota, a rate limit, or the size of a message
    /// (gRPC <c>RESOURCE_EXHAUSTED</c>).
    /// </summary>
    ResourceExhausted,

    /// <summary>
    /// The runtime is not in a state in which the operation can run
    /// (gRPC <c>FAILED_PRECONDITION</c>).
    /// </summary>
    FailedPrecondition,

    /// <summary>
    /// The operation was aborted, typically because of a conflict with another operation
    /// (gRPC <c>ABORTED</c>).
    /// </summary>
    Aborted,

    /// <summary>
    /// A value is outside the range the operation accepts (gRPC <c>OUT_OF_RANGE</c>).
    /// </summary>
    OutOfRange,

    /// <summary>
    /// The runtime does not implement or has not enabled the operation
    /// (gRPC <c>UNIMPLEMENTED</c>).
    /// </summary>
    Unimplemented,

    /// <summary>
    /// The runtime reported an internal error, or answered in a way the SDK could not use
    /// (gRPC <c>INTERNAL</c>).
    /// </summary>
    Internal,

    /// <summary>
    /// The runtime could not be reached or is not serving requests. The call is usually safe
    /// to repeat after a pause (gRPC <c>UNAVAILABLE</c>).
    /// </summary>
    Unavailable,

    /// <summary>
    /// Data was lost or corrupted and cannot be recovered (gRPC <c>DATA_LOSS</c>).
    /// </summary>
    DataLoss,
}
