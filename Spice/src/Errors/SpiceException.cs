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
/// The exception the SDK throws when a query fails: the runtime rejected it, the runtime could
/// not be reached, or the result stream broke while it was being read.
/// </summary>
/// <remarks>
/// <see cref="Status"/> says why. <see cref="Exception.Message"/> is the message the runtime
/// sent, and <see cref="Exception.InnerException"/> is the error of the underlying transport.
/// Cancelling a call through a <see cref="System.Threading.CancellationToken"/> throws
/// <see cref="OperationCanceledException"/>, and invalid arguments throw
/// <see cref="ArgumentException"/>; neither is a <see cref="SpiceException"/>.
/// </remarks>
[Serializable]
public class SpiceException : Exception
{
    /// <summary>
    /// Why the call failed.
    /// </summary>
    public SpiceStatus Status { get; }

    /// <summary>
    /// Creates an exception with a status and a message.
    /// </summary>
    /// <param name="status">Why the call failed</param>
    /// <param name="message">The message that describes the failure</param>
    public SpiceException(SpiceStatus status, string message) : base(message)
    {
        Status = status;
    }

    /// <summary>
    /// Creates an exception with a status, a message and the error that caused it.
    /// </summary>
    /// <param name="status">Why the call failed</param>
    /// <param name="message">The message that describes the failure</param>
    /// <param name="innerException">The error of the underlying transport, if any</param>
    public SpiceException(SpiceStatus status, string message, Exception? innerException)
        : base(message, innerException)
    {
        Status = status;
    }
}
