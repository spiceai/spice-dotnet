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

namespace Spice.Flight;

/// <summary>
/// Puts the SDK's user agent in front of the one the gRPC client sets on each request. The
/// gRPC client writes its own <c>User-Agent</c> on every request, which overrides a default
/// header on the HTTP client, and the runtime reads the first product of the header to tell
/// which client is calling.
/// </summary>
internal sealed class UserAgentHandler : DelegatingHandler
{
    private const string UserAgentHeader = "User-Agent";

    private readonly string _userAgent;

    internal UserAgentHandler(string userAgent, HttpMessageHandler innerHandler) : base(innerHandler)
    {
        _userAgent = userAgent;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var userAgent = request.Headers.TryGetValues(UserAgentHeader, out var transport)
            ? $"{_userAgent} {string.Join(" ", transport)}"
            : _userAgent;
        request.Headers.Remove(UserAgentHeader);
        request.Headers.TryAddWithoutValidation(UserAgentHeader, userAgent);

        return base.SendAsync(request, cancellationToken);
    }
}
