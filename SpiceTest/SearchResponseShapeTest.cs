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
using System.Text;
using Spice.Errors;
using Spice.Http;
using Spice.Search;

namespace SpiceTest;

/// <summary>
/// What <c>SearchAsync</c> makes of a <c>200</c> from <c>/v1/search</c>. The runtime always
/// writes <c>results</c> and <c>duration_ms</c>, and each match's <c>dataset</c> and
/// <c>_score</c>, so a body without them is not a search that found nothing.
/// </summary>
[TestFixture]
public class SearchResponseShapeTest
{
    private const string HttpAddress = "http://localhost:8090";

    private static Task<SearchResponse> Search(string body)
    {
        var runtime = new FakeRuntime(body);
        var client = new SpiceHttpClient(HttpAddress, apiKey: null, userAgent: null, runtime);
        return client.SearchAsync(new SearchRequest("tickets to Tokyo"));
    }

    [TestCase("{}", "no \"results\"")]
    [TestCase("""{"error":"upstream timed out"}""", "no \"results\"")]
    [TestCase("null", "null, not an object")]
    [TestCase("""{"results":null,"duration_ms":3}""", "\"results\" that is null, not an array")]
    [TestCase("""{"results":{},"duration_ms":3}""", "\"results\" that is an object, not an array")]
    [TestCase("""{"results":[]}""", "no \"duration_ms\"")]
    [TestCase("""{"results":[],"duration_ms":"3"}""", "\"duration_ms\" that is a string, not a number")]
    [TestCase("""{"RESULTS":[],"DURATION_MS":3}""", "no \"results\"")]
    [TestCase("""{"results":[null],"duration_ms":3}""", "result 0 is null, not an object")]
    [TestCase("""{"results":[{"dataset":"a","_score":0.5},{}],"duration_ms":3}""", "result 1 has no \"dataset\"")]
    [TestCase("""{"results":[{"_score":0.5,"dataset":7}],"duration_ms":3}""", "result 0 has a \"dataset\" that is a number, not a string")]
    [TestCase("""{"results":[{"dataset":"a"}],"duration_ms":3}""", "result 0 has no \"_score\"")]
    [TestCase("""{"results":[{"dataset":"a","_score":"high"}],"duration_ms":3}""", "result 0 has a \"_score\" that is a string, not a number")]
    [TestCase("""{"results":[{"dataset":"a","_score":0.5,"data":null}],"duration_ms":3}""", "result 0 has a \"data\" that is null, not an object")]
    [TestCase("""{"results":[{"dataset":"a","_score":0.5,"matches":[]}],"duration_ms":3}""", "result 0 has a \"matches\" that is an array, not an object")]
    public void ABodyThatIsNotASearchResponse_IsAnError(string body, string problem)
    {
        var thrown = Assert.ThrowsAsync<SpiceException>(() => Search(body));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Internal));
            Assert.That(thrown.Message, Does.Contain("The runtime's answer to POST /v1/search could not be read"));
            Assert.That(thrown.Message, Does.Contain(problem));
        });
    }

    [Test]
    public async Task ASearchThatFoundNothing_IsAnEmptyResponse()
    {
        var response = await Search("""{"results":[],"duration_ms":0}""");

        Assert.Multiple(() =>
        {
            Assert.That(response.Results, Is.Empty);
            Assert.That(response.DurationMs, Is.Zero);
        });
    }

    [Test]
    public async Task AMatchWithOnlyTheFieldsTheRuntimeAlwaysWrites_IsRead()
    {
        var response = await Search(
            """{"results":[{"matches":{"body":["a"]},"_score":0.75,"dataset":"docs"}],"duration_ms":12,"added_later":true}""");
        var match = response.Results[0];

        Assert.Multiple(() =>
        {
            Assert.That(response.DurationMs, Is.EqualTo(12));
            Assert.That(match.Dataset, Is.EqualTo("docs"));
            Assert.That(match.Score, Is.EqualTo(0.75).Within(1e-12));
            Assert.That(match.Matches["body"][0].GetString(), Is.EqualTo("a"));
            Assert.That(match.Data, Is.Empty);
            Assert.That(match.PrimaryKey, Is.Empty);
        });
    }

    [Test]
    public async Task AScoreUnderTheNameOlderRuntimesUsed_IsRead()
    {
        var response = await Search("""{"results":[{"dataset":"docs","score":0.25}],"duration_ms":1}""");

        Assert.That(response.Results[0].Score, Is.EqualTo(0.25).Within(1e-12));
    }

    private sealed class FakeRuntime : HttpMessageHandler
    {
        private readonly string _body;

        public FakeRuntime(string body)
        {
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
    }
}
