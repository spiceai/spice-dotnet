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
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Server;
using Apache.Arrow.Types;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spice;

namespace SpiceTest;

/// <summary>
/// A loopback Flight server whose every step a test controls: what <c>GetFlightInfo</c>,
/// <c>DoGet</c> and <c>DoAction</c> do, and when each record batch is sent. It also records
/// what the server saw, including a client that cancelled a call.
/// </summary>
/// <remarks>
/// The gRPC host creates a new <see cref="FlightServer"/> for each call, so the script is static
/// state. Fixtures that use it must be <see cref="NonParallelizableAttribute"/>.
/// </remarks>
internal sealed class ScriptedFlightServer : IAsyncDisposable
{
    /// <summary>How long a test waits for something that should happen at once.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static ServerScript _script = new();

    private readonly WebApplication _app;

    private ScriptedFlightServer(WebApplication app)
    {
        _app = app;
    }

    public static async Task<ScriptedFlightServer> StartAsync()
    {
        _script = new ServerScript();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
            o.Listen(System.Net.IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc().AddFlightServer<Server>();

        var app = builder.Build();
        app.MapFlightEndpoint();
        await app.StartAsync().ConfigureAwait(false);
        return new ScriptedFlightServer(app);
    }

#pragma warning disable CA1822 // The script is static (see the remarks), but it belongs to this server.
    public ServerScript Script => _script;
#pragma warning restore CA1822

    public SpiceClient BuildClient(int maxRetries = 0) => new SpiceClientBuilder()
        .WithFlightAddress($"grpc://{new Uri(_app.Urls.First()).Authority}")
        .WithMaxRetries(maxRetries)
        .Build();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>A one-column batch of <paramref name="values"/> with the script's default schema.</summary>
    public static RecordBatch Batch(params long[] values)
    {
        var column = new Int64Array.Builder();
        foreach (var value in values)
        {
            column.Append(value);
        }

        return new RecordBatch(DefaultSchema, new IArrowArray[] { column.Build() }, values.Length);
    }

    public static readonly Schema DefaultSchema = new Schema.Builder()
        .Field(f => f.Name("n").DataType(Int64Type.Default).Nullable(false))
        .Build();

    /// <summary>What the server does, and what it saw.</summary>
    internal sealed class ServerScript
    {
        private int _getFlightInfoCalls;
        private int _doGetCalls;
        private int _batchesSent;

        public Schema Schema { get; set; } = DefaultSchema;

        /// <summary>The batches <c>DoGet</c> sends, in order.</summary>
        public List<RecordBatch> Batches { get; } = new();

        /// <summary>Runs in <c>GetFlightInfo</c> before it answers. The argument is the call number, from 1.</summary>
        public Func<int, ServerCallContext, Task>? OnGetFlightInfo { get; set; }

        /// <summary>Runs in <c>DoGet</c> before the schema is sent.</summary>
        public Func<ServerCallContext, Task>? BeforeSchema { get; set; }

        /// <summary>Runs in <c>DoGet</c> before the batch at the given index is sent.</summary>
        public Func<int, ServerCallContext, Task>? BeforeBatch { get; set; }

        /// <summary>Runs in <c>DoAction</c> before it answers.</summary>
        public Func<ServerCallContext, Task>? OnDoAction { get; set; }

        /// <summary>The body <c>DoAction</c> answers with.</summary>
        public string ActionResponse { get; set; } = """{"query_id":"q-1","status":"PENDING"}""";

        /// <summary>The request body of each <c>DoAction</c> call, in order.</summary>
        public List<string> ActionBodies { get; } = new();

        public int GetFlightInfoCalls => Volatile.Read(ref _getFlightInfoCalls);

        public int DoGetCalls => Volatile.Read(ref _doGetCalls);

        /// <summary>How many batches <c>DoGet</c> has written to the client.</summary>
        public int BatchesSent => Volatile.Read(ref _batchesSent);

        /// <summary>Completes when the client cancels a <c>GetFlightInfo</c> call.</summary>
        public TaskCompletionSource GetFlightInfoCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the client cancels a <c>DoGet</c> call.</summary>
        public TaskCompletionSource DoGetCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the client cancels a <c>DoAction</c> call.</summary>
        public TaskCompletionSource DoActionCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CountGetFlightInfo() => Interlocked.Increment(ref _getFlightInfoCalls);

        public void CountDoGet() => Interlocked.Increment(ref _doGetCalls);

        public void CountBatch() => Interlocked.Increment(ref _batchesSent);
    }

    private sealed class Server : FlightServer
    {
        public override async Task<FlightInfo> GetFlightInfo(FlightDescriptor request, ServerCallContext context)
        {
            var script = _script;
            var call = script.CountGetFlightInfo();
            try
            {
                if (script.OnGetFlightInfo != null)
                {
                    await script.OnGetFlightInfo(call, context).ConfigureAwait(false);
                }

                var endpoint = new FlightEndpoint(new FlightTicket("results"), System.Array.Empty<FlightLocation>());
                return new FlightInfo(script.Schema, request, new[] { endpoint }, -1, -1);
            }
            finally
            {
                RecordCancellation(context, script.GetFlightInfoCancelled);
            }
        }

        public override async Task DoGet(FlightTicket ticket, FlightServerRecordBatchStreamWriter responseStream, ServerCallContext context)
        {
            var script = _script;
            script.CountDoGet();
            try
            {
                if (script.BeforeSchema != null)
                {
                    await script.BeforeSchema(context).ConfigureAwait(false);
                }

                await responseStream.SetupStream(script.Schema).ConfigureAwait(false);

                for (var i = 0; i < script.Batches.Count; i++)
                {
                    if (script.BeforeBatch != null)
                    {
                        await script.BeforeBatch(i, context).ConfigureAwait(false);
                    }

                    await responseStream.WriteAsync(script.Batches[i]).ConfigureAwait(false);
                    script.CountBatch();
                }
            }
            finally
            {
                RecordCancellation(context, script.DoGetCancelled);
            }
        }

        public override async Task DoAction(FlightAction request, IAsyncStreamWriter<FlightResult> responseStream, ServerCallContext context)
        {
            var script = _script;
            lock (script.ActionBodies)
            {
                script.ActionBodies.Add(request.Body.ToStringUtf8());
            }

            try
            {
                if (script.OnDoAction != null)
                {
                    await script.OnDoAction(context).ConfigureAwait(false);
                }

                await responseStream.WriteAsync(new FlightResult(script.ActionResponse)).ConfigureAwait(false);
            }
            finally
            {
                RecordCancellation(context, script.DoActionCancelled);
            }
        }

        /// <summary>
        /// Records that the client cancelled the call. Checked as the method leaves rather than
        /// from a callback on the token: a callback registered here runs after the one that ends
        /// the wait the method is in, and by then the method has unregistered it.
        /// </summary>
        private static void RecordCancellation(ServerCallContext context, TaskCompletionSource cancelled)
        {
            if (context.CancellationToken.IsCancellationRequested)
            {
                cancelled.TrySetResult();
            }
        }
    }
}
