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
using Grpc.Core.Interceptors;
using Spice.Errors;

namespace Spice.Flight;

/// <summary>
/// Sits under the Flight client and converts every failure of a call into the exception the
/// SDK throws (see <see cref="TransportErrors"/>): when the call starts, when its response or
/// headers arrive, and on each read from or write to its streams. Working at this level covers
/// result streams that the caller reads long after the SDK method has returned.
/// </summary>
internal sealed class ErrorMappingInterceptor : Interceptor
{
    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        BlockingUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        try
        {
            return continuation(request, context);
        }
        catch (RpcException ex)
        {
            throw TransportErrors.ToSdkException(ex, context.Options.CancellationToken);
        }
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        var token = context.Options.CancellationToken;
        var call = Start(() => continuation(request, context), token);
        return new AsyncUnaryCall<TResponse>(
            Observed(Mapped(call.ResponseAsync, token)),
            CallState.Headers,
            CallState.Status,
            CallState.Trailers,
            CallState.Dispose,
            new CallState(() => call.ResponseHeadersAsync, call.GetStatus, call.GetTrailers, call.Dispose, token));
    }

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        var token = context.Options.CancellationToken;
        var call = Start(() => continuation(request, context), token);
        return new AsyncServerStreamingCall<TResponse>(
            new MappingStreamReader<TResponse>(call.ResponseStream, token),
            CallState.Headers,
            CallState.Status,
            CallState.Trailers,
            CallState.Dispose,
            new CallState(() => call.ResponseHeadersAsync, call.GetStatus, call.GetTrailers, call.Dispose, token));
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncClientStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        var token = context.Options.CancellationToken;
        var call = Start(() => continuation(context), token);
        return new AsyncClientStreamingCall<TRequest, TResponse>(
            new MappingStreamWriter<TRequest>(call.RequestStream, token),
            Observed(Mapped(call.ResponseAsync, token)),
            CallState.Headers,
            CallState.Status,
            CallState.Trailers,
            CallState.Dispose,
            new CallState(() => call.ResponseHeadersAsync, call.GetStatus, call.GetTrailers, call.Dispose, token));
    }

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncDuplexStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        var token = context.Options.CancellationToken;
        var call = Start(() => continuation(context), token);
        return new AsyncDuplexStreamingCall<TRequest, TResponse>(
            new MappingStreamWriter<TRequest>(call.RequestStream, token),
            new MappingStreamReader<TResponse>(call.ResponseStream, token),
            CallState.Headers,
            CallState.Status,
            CallState.Trailers,
            CallState.Dispose,
            new CallState(() => call.ResponseHeadersAsync, call.GetStatus, call.GetTrailers, call.Dispose, token));
    }

    private static TCall Start<TCall>(Func<TCall> start, CancellationToken token)
    {
        try
        {
            return start();
        }
        catch (RpcException ex)
        {
            throw TransportErrors.ToSdkException(ex, token);
        }
    }

    private static async Task<T> Mapped<T>(Task<T> task, CancellationToken token)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (RpcException ex)
        {
            throw TransportErrors.ToSdkException(ex, token);
        }
    }

    /// <summary>
    /// A converted task exists whether or not the caller awaits it. Looking at its exception
    /// keeps a failure nobody awaited from being raised as an unobserved task exception.
    /// </summary>
    private static Task<T> Observed<T>(Task<T> task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// The parts of a call that every call shape shares: headers, status, trailers, disposal.
    /// </summary>
    private sealed class CallState
    {
        internal static readonly Func<object, Task<Metadata>> Headers = static state => ((CallState)state).GetHeaders();
        internal static readonly Func<object, Grpc.Core.Status> Status = static state => ((CallState)state)._getStatus();
        internal static readonly Func<object, Metadata> Trailers = static state => ((CallState)state).GetTrailers();
        internal static readonly Action<object> Dispose = static state => ((CallState)state)._dispose();

        private readonly Func<Task<Metadata>> _getHeaders;
        private readonly Func<Grpc.Core.Status> _getStatus;
        private readonly Func<Metadata> _getTrailers;
        private readonly Action _dispose;
        private readonly CancellationToken _token;
        private Task<Metadata>? _headers;

        internal CallState(
            Func<Task<Metadata>> getHeaders, Func<Grpc.Core.Status> getStatus, Func<Metadata> getTrailers, Action dispose,
            CancellationToken token)
        {
            _getHeaders = getHeaders;
            _getStatus = getStatus;
            _getTrailers = getTrailers;
            _dispose = dispose;
            _token = token;
        }

        private Task<Metadata> GetHeaders()
        {
            var headers = Volatile.Read(ref _headers);
            if (headers != null)
            {
                return headers;
            }

            var created = Observed(Mapped(_getHeaders(), _token));
            return Interlocked.CompareExchange(ref _headers, created, null) ?? created;
        }

        private Metadata GetTrailers()
        {
            try
            {
                return _getTrailers();
            }
            catch (RpcException ex)
            {
                throw TransportErrors.ToSdkException(ex, _token);
            }
        }
    }

    private sealed class MappingStreamReader<T> : IAsyncStreamReader<T>
    {
        private readonly IAsyncStreamReader<T> _inner;
        private readonly CancellationToken _callToken;

        internal MappingStreamReader(IAsyncStreamReader<T> inner, CancellationToken callToken)
        {
            _inner = inner;
            _callToken = callToken;
        }

        public T Current => _inner.Current;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            try
            {
                return await _inner.MoveNext(cancellationToken).ConfigureAwait(false);
            }
            catch (RpcException ex)
            {
                throw TransportErrors.ToSdkException(ex, _callToken, cancellationToken);
            }
        }
    }

    private sealed class MappingStreamWriter<T> : IClientStreamWriter<T>
    {
        private readonly IClientStreamWriter<T> _inner;
        private readonly CancellationToken _callToken;

        internal MappingStreamWriter(IClientStreamWriter<T> inner, CancellationToken callToken)
        {
            _inner = inner;
            _callToken = callToken;
        }

        public WriteOptions? WriteOptions
        {
            get => _inner.WriteOptions;
            set => _inner.WriteOptions = value;
        }

        public async Task WriteAsync(T message)
        {
            try
            {
                await _inner.WriteAsync(message).ConfigureAwait(false);
            }
            catch (RpcException ex)
            {
                throw TransportErrors.ToSdkException(ex, _callToken);
            }
        }

#if !NETSTANDARD2_0
        public async Task WriteAsync(T message, CancellationToken cancellationToken)
        {
            try
            {
                await _inner.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (RpcException ex)
            {
                throw TransportErrors.ToSdkException(ex, _callToken, cancellationToken);
            }
        }
#endif

        public async Task CompleteAsync()
        {
            try
            {
                await _inner.CompleteAsync().ConfigureAwait(false);
            }
            catch (RpcException ex)
            {
                throw TransportErrors.ToSdkException(ex, _callToken);
            }
        }
    }
}
