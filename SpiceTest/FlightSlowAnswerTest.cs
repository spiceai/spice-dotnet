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
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Spice;

namespace SpiceTest;

/// <summary>
/// A Flight call has no deadline unless the caller cancels it: a query the runtime takes long
/// to start is still answered. HttpClient's own 100 second timeout must not end it, with or
/// without an API key.
/// </summary>
[TestFixture]
[NonParallelizable]
public class FlightSlowAnswerTest
{
    private static readonly TimeSpan AnswerDelay = TimeSpan.FromSeconds(105);

    [TestCase(false)]
    [TestCase(true)]
    public void KeyedChannel_HasNoHttpClientTimeout(bool bearerAuth)
    {
        var options = Spice.Flight.SpiceFlightClient.GetGrpcChannelOptions(
            bearerAuth ? null : "app", "plain-key", null, false, bearerAuth: bearerAuth);

        Assert.That(options.HttpClient, Is.Not.Null);
        Assert.That(options.HttpClient!.Timeout, Is.EqualTo(Timeout.InfiniteTimeSpan));
    }

    [Test]
    [Explicit("Waits 105 seconds for the answer.")]
    [Category("Slow")]
    public async Task SqlAsync_WaitsForAnAnswerThatTakesLongerThan100Seconds_WithAndWithoutAnApiKey()
    {
        await using var app = await StartServerAsync();
        var address = $"grpc://{new Uri(app.Urls.First()).Authority}";

        // Both queries wait at the same time, so the test takes one delay, not two.
        var withoutKey = CountRowsAsync(address, apiKey: null);
        var withKey = CountRowsAsync(address, apiKey: "plain-key");

        Assert.Multiple(() =>
        {
            Assert.That(async () => await withoutKey, Is.EqualTo(1), "without an API key");
            Assert.That(async () => await withKey, Is.EqualTo(1), "with an API key");
        });
    }

    private static async Task<long> CountRowsAsync(string address, string? apiKey)
    {
        var builder = new SpiceClientBuilder().WithFlightAddress(address).WithMaxRetries(0);
        if (apiKey != null)
        {
            builder.WithApiKey(apiKey);
        }

        using var client = builder.Build();
        using var reader = await client.SqlAsync("SELECT 1").ConfigureAwait(false);

        long rows = 0;
        await foreach (var batch in reader.ConfigureAwait(false))
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        return rows;
    }

    private static async Task<WebApplication> StartServerAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
            o.Listen(System.Net.IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc().AddFlightServer<SlowFlightServer>();
        var app = builder.Build();
        app.MapFlightEndpoint();
        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    private sealed class SlowFlightServer : FlightServer
    {
        private static readonly RecordBatch Batch = BuildBatch();

        private static RecordBatch BuildBatch()
        {
            var schema = new Schema.Builder()
                .Field(f => f.Name("one").DataType(Apache.Arrow.Types.Int64Type.Default))
                .Build();
            return new RecordBatch(schema, new IArrowArray[] { new Int64Array.Builder().Append(1).Build() }, 1);
        }

        public override async Task<FlightInfo> GetFlightInfo(FlightDescriptor request, ServerCallContext context)
        {
            await Task.Delay(AnswerDelay, context.CancellationToken).ConfigureAwait(false);
            var endpoint = new FlightEndpoint(new FlightTicket("one"), System.Array.Empty<FlightLocation>());
            return new FlightInfo(Batch.Schema, request, new[] { endpoint }, 1, -1);
        }

        public override async Task DoGet(FlightTicket ticket, FlightServerRecordBatchStreamWriter responseStream,
            ServerCallContext context)
        {
            await responseStream.WriteAsync(Batch).ConfigureAwait(false);
        }
    }
}
