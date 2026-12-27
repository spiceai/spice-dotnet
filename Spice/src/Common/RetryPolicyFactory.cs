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

using Polly;
using Polly.Retry;
using Spice.Errors;

namespace Spice.Common;

/// <summary>
/// Factory for creating retry policies used by Spice clients.
/// Centralizes the retry configuration of the Flight client.
/// </summary>
internal static class RetryPolicyFactory
{
    /// <summary>
    /// Creates an async retry policy for failed Flight calls (used by Flight client). A call
    /// is repeated when its status says the failure may be temporary.
    /// </summary>
    public static AsyncRetryPolicy CreateRpcRetryPolicy(int maxRetries, Action<Exception, TimeSpan, int>? onRetry = null)
    {
        return Policy
            .Handle<SpiceException>(ex =>
                ex.InnerException is Grpc.Core.RpcException
                && ex.Status is SpiceStatus.Unavailable
                    or SpiceStatus.DeadlineExceeded
                    or SpiceStatus.Aborted
                    or SpiceStatus.Internal
                    or SpiceStatus.Unknown)
            .WaitAndRetryAsync(
                retryCount: maxRetries,
                sleepDurationProvider: CalculateSleepDuration,
                onRetry: (exception, timespan, retryAttempt, _) =>
                {
                    onRetry?.Invoke(exception, timespan, retryAttempt);
                });
    }

    /// <summary>
    /// Calculates the sleep duration for exponential backoff.
    /// </summary>
    public static TimeSpan CalculateSleepDuration(int retryAttempt)
    {
        return TimeSpan.FromSeconds(retryAttempt * 1.5);
    }

    /// <summary>
    /// Default retry logging action. Writes a warning to <see cref="System.Diagnostics.Trace"/>,
    /// so the application decides where it goes; standard output belongs to the application.
    /// </summary>
    public static void LogRetry(string clientType, Exception exception, TimeSpan timespan, int retryAttempt)
    {
        System.Diagnostics.Trace.TraceWarning($"{clientType} request failed. Waiting {timespan} before next retry. Retry attempt {retryAttempt}. Error: {exception.Message}");
    }
}
