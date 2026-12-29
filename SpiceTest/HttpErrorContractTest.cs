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

using System.Net;
using System.Text;
using System.Text.Json;
using Spice.Errors;
using Spice.Http;
using Spice.Nsql;
using Spice.Search;

namespace SpiceTest;

/// <summary>
/// What the HTTP methods throw. A request that fails throws <see cref="SpiceException"/>, the
/// same type the Flight methods throw, with a status that says why. Cancelling the caller's
/// token throws <see cref="OperationCanceledException"/>, and an argument the SDK can reject
/// itself throws <see cref="ArgumentException"/> before anything is sent.
/// </summary>
[TestFixture]
public class HttpErrorContractTest
{
    private const string HttpAddress = "http://runtime.test:8090";
    private const string QueryId = "0198f0a1-9c3d-7c4e-8a11-2b3c4d5e6f70";

    private static readonly (string Name, Func<SpiceHttpClient, CancellationToken, Task> Call)[] Methods =
    {
        ("RefreshDatasetAsync", (client, token) => client.RefreshDatasetAsync("orders", token)),
        ("GetRuntimeStatusAsync", (client, token) => client.GetRuntimeStatusAsync(token)),
        ("SearchAsync", (client, token) => client.SearchAsync(new SearchRequest("text"), token)),
        ("ListActiveQueriesAsync", (client, token) => client.ListActiveQueriesAsync(token)),
        ("CancelActiveQueryAsync", (client, token) => client.CancelActiveQueryAsync(QueryId, token)),
        ("NsqlAsync", (client, token) => client.NsqlAsync(new NsqlRequest("how many orders"), token)),
        ("NsqlGenerateSqlAsync", (client, token) => client.NsqlGenerateSqlAsync(new NsqlRequest("how many orders"), token)),
    };

    // The status each HTTP status code becomes.
    //  - google.rpc.Code documents the HTTP status that goes with each status code:
    //    400, 401, 403, 404, 429, 499, 500, 501, 503 and 504 below come from it.
    //  - gRPC's "HTTP to gRPC Status Code Mapping" gives 502.
    //  - 409 is what the runtime's HTTP API answers where its Flight API answers
    //    FAILED_PRECONDITION (a query that has not completed yet).
    //  - 408 is the runtime giving up on a request it could not serve in time, and 422 a request
    //    it could read but not process (RFC 9110, sections 15.5.9 and 15.5.21).
    //  - A status code that none of these name is Unknown.
    private static readonly (int Http, SpiceStatus Status)[] Statuses =
    {
        (400, SpiceStatus.InvalidArgument),
        (401, SpiceStatus.FailedToAuthenticate),
        (403, SpiceStatus.PermissionDenied),
        (404, SpiceStatus.NotFound),
        (408, SpiceStatus.DeadlineExceeded),
        (409, SpiceStatus.FailedPrecondition),
        (422, SpiceStatus.InvalidArgument),
        (429, SpiceStatus.ResourceExhausted),
        (499, SpiceStatus.Cancelled),
        (500, SpiceStatus.Internal),
        (501, SpiceStatus.Unimplemented),
        (502, SpiceStatus.Unavailable),
        (503, SpiceStatus.Unavailable),
        (504, SpiceStatus.DeadlineExceeded),
        (418, SpiceStatus.Unknown),
    };

    private static IEnumerable<TestCaseData> MethodsAndStatuses() =>
        from method in Methods
        from status in Statuses
        select new TestCaseData(method.Name, status.Http, status.Status);

    private static IEnumerable<string> MethodNames() => Methods.Select(method => method.Name);

    private static readonly string[] MethodsThatParseJson =
        { "GetRuntimeStatusAsync", "SearchAsync", "ListActiveQueriesAsync", "NsqlAsync" };

    private static Func<SpiceHttpClient, CancellationToken, Task> Method(string name) =>
        Methods.Single(method => method.Name == name).Call;

    [TestCaseSource(nameof(MethodsAndStatuses))]
    public void AFailedResponse_ThrowsSpiceException_WithTheStatusOfTheHttpStatus(
        string method, int httpStatus, SpiceStatus expected)
    {
        using var runtime = new FakeRuntime((_, _) => Respond(httpStatus, """{"error":"the runtime's own words"}"""));
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var thrown = Assert.ThrowsAsync<SpiceException>(() => Method(method)(client, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(expected));
            Assert.That(thrown.Message, Is.Not.Empty);
            Assert.That(runtime.Requests, Is.EqualTo(1));
        });
    }

    [TestCaseSource(nameof(MethodNames))]
    public void AFailedResponse_CarriesWhatTheRuntimeSaid(string method)
    {
        using var runtime = new FakeRuntime((_, _) => Respond(500, """{"error":"the runtime's own words"}"""));
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var thrown = Assert.ThrowsAsync<SpiceException>(() => Method(method)(client, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.Contain("the runtime's own words"));
            Assert.That(thrown.Message, Does.Contain("500"));
        });
    }

    [TestCaseSource(nameof(MethodNames))]
    public void ARuntimeThatCannotBeReached_ThrowsSpiceException_Unavailable(string method)
    {
        var refused = new HttpRequestException("Connection refused (runtime.test:8090)");
        using var runtime = new FakeRuntime((_, _) => throw refused);
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var thrown = Assert.ThrowsAsync<SpiceException>(() => Method(method)(client, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Unavailable));
            Assert.That(thrown.InnerException, Is.SameAs(refused));
            Assert.That(thrown.Message, Does.Contain("Connection refused"));
        });
    }

    // HttpClient reports its own timeout as a cancellation that the caller did not ask for.
    [TestCaseSource(nameof(MethodNames))]
    public void ARequestThatTimesOut_ThrowsSpiceException_DeadlineExceeded(string method)
    {
        using var runtime = new FakeRuntime((_, _) =>
            throw new TaskCanceledException("The request timed out.", new TimeoutException()));
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var thrown = Assert.ThrowsAsync<SpiceException>(() => Method(method)(client, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.DeadlineExceeded));
            Assert.That(thrown.InnerException, Is.InstanceOf<OperationCanceledException>());
        });
    }

    [TestCaseSource(nameof(MethodNames))]
    public void CancellingTheToken_ThrowsOperationCanceled(string method)
    {
        using var runtime = new FakeRuntime(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);
        using var cancellation = new CancellationTokenSource();

        var call = Method(method)(client, cancellation.Token);
        cancellation.Cancel();

        var thrown = Assert.CatchAsync<OperationCanceledException>(() => call);
        Assert.That(thrown!.CancellationToken, Is.EqualTo(cancellation.Token));
    }

    [TestCaseSource(nameof(MethodsThatParseJson))]
    public void AnAnswerThatIsNotTheExpectedJson_ThrowsSpiceException_Internal(string method)
    {
        using var runtime = new FakeRuntime((_, _) => Respond(200, "<html>not what was asked for</html>"));
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var thrown = Assert.ThrowsAsync<SpiceException>(() => Method(method)(client, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Internal));
            Assert.That(thrown.InnerException, Is.InstanceOf<JsonException>());
        });
    }

    [TestCaseSource(nameof(MethodsThatParseJson))]
    public void AnAnswerThatIsNotTheExpectedJson_NamesTheRequestThatWasSent(string method)
    {
        string? sent = null;
        using var runtime = new FakeRuntime((request, _) =>
        {
            sent = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            return Respond(200, "<html>not what was asked for</html>");
        });
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var thrown = Assert.ThrowsAsync<SpiceException>(() => Method(method)(client, CancellationToken.None));

        Assert.That(thrown!.Message, Does.Contain($"The runtime's answer to {sent} could not be read"));
    }

    [Test]
    public void AnArgumentTheSdkCanReject_ThrowsArgumentException_AndNothingIsSent()
    {
        using var runtime = new FakeRuntime((_, _) => Respond(200, "{}"));
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<ArgumentException>(() => client.RefreshDatasetAsync(" "));
            Assert.ThrowsAsync<ArgumentException>(() => client.RefreshDatasetAsync("a/b"));
            Assert.ThrowsAsync<ArgumentException>(() => client.CancelActiveQueryAsync("not-a-query-id"));
            Assert.ThrowsAsync<ArgumentNullException>(() => client.SearchAsync(null!));
            Assert.ThrowsAsync<ArgumentNullException>(() => client.NsqlAsync(null!));
            Assert.That(runtime.Requests, Is.Zero);
        });
    }

    // The probes answer a question, so a runtime that cannot be reached is an answer and not an error.
    [Test]
    public async Task TheProbes_StillReportAnUnreachableRuntimeAsFalse()
    {
        using var runtime = new FakeRuntime((_, _) => throw new HttpRequestException("Connection refused"));
        using var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);

        var healthy = await client.IsSpiceHealthyAsync();
        var ready = await client.IsSpiceReadyAsync();

        Assert.Multiple(() =>
        {
            Assert.That(healthy, Is.False);
            Assert.That(ready, Is.False);
        });
    }

    private static Task<HttpResponseMessage> Respond(int status, string body) =>
        Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

    private sealed class FakeRuntime : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        private int _requests;

        public FakeRuntime(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            _respond = respond;
        }

        public int Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return _respond(request, cancellationToken);
        }
    }
}
