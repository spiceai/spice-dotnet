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

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Spice;
using Spice.Config;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// A user agent set with <c>WithUserAgent</c> is sent as it is on HTTP and Flight calls, and one
/// that cannot be sent in a header (RFC 9110, section 5.5) is refused when it is set.
/// </summary>
[TestFixture]
[NonParallelizable]
public class UserAgentCharactersTest
{
    [TestCase("Acme, Inc.")]
    [TestCase("orders-service@2.1")]
    [TestCase("billing:worker [prod]")]
    public async Task ACustomUserAgent_IsSentAsItIsOnHttpAndFlightCalls(string userAgent)
    {
        var httpUserAgents = new ConcurrentQueue<string>();
        await using var http = await StartStatusServerAsync(httpUserAgents);
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var flight = await StartServerAsync(state);

        using var client = new SpiceClientBuilder()
            .WithHttpAddress(http.Urls.First())
            .WithFlightAddress(FlightAddress(flight))
            .WithUserAgent(userAgent)
            .WithMaxRetries(0)
            .Build();

        await client.GetRuntimeStatusAsync();
        using (var reader = await client.SqlAsync("SELECT 1"))
        {
            Assert.That(await reader.ReadNextRecordBatchAsync(), Is.Not.Null);
        }

        var expected = $"{userAgent} {SpiceUserAgent.agent()}";
        Assert.Multiple(() =>
        {
            Assert.That(httpUserAgents, Is.EqualTo(new[] { expected }));
            Assert.That(state.Calls, Is.Not.Empty);
            Assert.That(state.Calls.Select(c => c.UserAgent), Has.All.StartsWith($"{expected} grpc-dotnet/"));
        });
    }

    [TestCase("my-app\nX-Injected: 1")]
    [TestCase("my-app\r\nX-Injected: 1")]
    [TestCase("my-app\u0000")]
    [TestCase("Café/1.0")]
    public void AUserAgentThatCannotBeSentInAHeader_IsRefusedWhenItIsSet(string userAgent)
    {
        var builder = new SpiceClientBuilder();

        var ex = Assert.Throws<ArgumentException>(() => builder.WithUserAgent(userAgent));
        Assert.That(ex!.ParamName, Is.EqualTo("userAgent"));
    }

    private static async Task<WebApplication> StartStatusServerAsync(ConcurrentQueue<string> userAgents)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
            o.Listen(System.Net.IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http1));

        var app = builder.Build();
        app.MapGet("/v1/status", (HttpContext context) =>
        {
            userAgents.Enqueue(context.Request.Headers.UserAgent.ToString());
            return Results.Text("""[{"name":"http","endpoint":"127.0.0.1:8090","status":"Ready"}]""", "application/json");
        });

        await app.StartAsync().ConfigureAwait(false);
        return app;
    }
}
