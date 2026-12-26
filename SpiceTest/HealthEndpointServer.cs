/*
Copyright 2026 The Spice.ai OSS Authors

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

namespace SpiceTest;

/// <summary>
/// An HTTP server on a free loopback port, without TLS, that answers <c>/health</c> and records
/// the <c>X-API-Key</c> header of each request it receives.
/// </summary>
internal sealed class HealthEndpointServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private HealthEndpointServer(WebApplication app, ConcurrentQueue<string> apiKeys)
    {
        _app = app;
        ApiKeys = apiKeys;
    }

    /// <summary>The key each request carried, in order; an empty string for a request without one.</summary>
    public ConcurrentQueue<string> ApiKeys { get; }

    public string Address => _app.Urls.First();

    public static async Task<HealthEndpointServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
            o.Listen(System.Net.IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http1));

        var apiKeys = new ConcurrentQueue<string>();
        var app = builder.Build();
        app.MapGet("/health", (HttpContext context) =>
        {
            apiKeys.Enqueue(context.Request.Headers["X-API-Key"].ToString());
            return "ok";
        });

        await app.StartAsync().ConfigureAwait(false);
        return new HealthEndpointServer(app, apiKeys);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
