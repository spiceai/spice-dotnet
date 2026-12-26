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
using Spice.Config;
using Spice.Http;

namespace SpiceTest;

/// <summary>
/// HTTP requests carry the SDK's user agent, with the caller's in front when one is set.
/// </summary>
public class HttpUserAgentTest
{
    [Test]
    public async Task HttpCalls_SendTheSdkUserAgent()
    {
        Assert.That(await SentUserAgent(null), Is.EqualTo(SpiceUserAgent.agent()));
    }

    [Test]
    public async Task HttpCalls_PutACustomUserAgentBeforeTheSdkUserAgent()
    {
        Assert.That(await SentUserAgent("my-app/1.2"), Is.EqualTo($"my-app/1.2 {SpiceUserAgent.agent()}"));
    }

    private static async Task<string?> SentUserAgent(string? userAgent)
    {
        var handler = new RecordingHandler();
        using var client = new SpiceHttpClient("http://localhost:8090", apiKey: null, userAgent, handler);

        await client.IsSpiceReadyAsync();
        await client.RefreshDatasetAsync("orders");

        Assert.That(handler.UserAgents, Has.Count.EqualTo(2));
        Assert.That(handler.UserAgents[1], Is.EqualTo(handler.UserAgents[0]));
        return handler.UserAgents[0];
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string?> UserAgents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            UserAgents.Add(request.Headers.TryGetValues("User-Agent", out var values) ? string.Join(" ", values) : null);
            var status = request.Method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("ready") });
        }
    }
}
