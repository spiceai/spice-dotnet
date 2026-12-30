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

using Apache.Arrow;
using NUnit.Framework;
using Spice;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// An Arrow Utf8 or LargeUtf8 value is UTF-8, and UTF-8 has no encoding for a surrogate code
/// point (RFC 3629, section 3). A .NET string with an unpaired surrogate therefore has no Arrow
/// value: encoding it puts U+FFFD in its place, and the query would run with text the caller
/// never passed. It must be refused before anything is sent, with a message that names the
/// parameter.
/// </summary>
[TestFixture]
public class StringParamUnicodeTest
{
    private const char High = (char)0xD83D;
    private const char Low = (char)0xDE00;

    private static IEnumerable<TestCaseData> Unpaired()
    {
        yield return new TestCaseData("a" + High + "b", 1).SetName("{m}(string, lone high surrogate)");
        yield return new TestCaseData("a" + Low + "b", 1).SetName("{m}(string, lone low surrogate)");
        yield return new TestCaseData("ab" + High, 2).SetName("{m}(string, high surrogate at the end)");
        yield return new TestCaseData("" + Low + High, 0).SetName("{m}(string, pair in the wrong order)");
        yield return new TestCaseData(Param.String("a" + High + "b"), 1).SetName("{m}(Param.String, lone high surrogate)");
        yield return new TestCaseData(Param.LargeString("a" + Low + "b"), 1).SetName("{m}(Param.LargeString, lone low surrogate)");
        yield return new TestCaseData(Param.From("" + High + High + Low), 0).SetName("{m}(Param.From, high surrogate before a pair)");
    }

    [TestCaseSource(nameof(Unpaired))]
    public void TextWithAnUnpairedSurrogate_IsRefused(object value, int index)
    {
        var thrown = Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { 1L, value }));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.StartWith("Parameter $2 is not valid Unicode"));
            Assert.That(thrown.Message, Does.Contain($"unpaired surrogate at index {index}"));
        });
    }

    [Test]
    public void TextWithPairedSurrogates_BindsItsUtf8()
    {
        // U+1F600 is F0 9F 98 80 in UTF-8.
        var text = "a" + High + Low + "é";
        byte[] expected = { 0x61, 0xF0, 0x9F, 0x98, 0x80, 0xC3, 0xA9 };

        using var batch = ParameterBatch.CreateParameterBatch(new object?[]
        {
            text,
            Param.String(text),
            Param.LargeString(text),
            string.Empty,
        });

        Assert.Multiple(() =>
        {
            Assert.That(((StringArray)batch.Column(0)).GetBytes(0).ToArray(), Is.EqualTo(expected));
            Assert.That(((StringArray)batch.Column(1)).GetBytes(0).ToArray(), Is.EqualTo(expected));
            Assert.That(((LargeStringArray)batch.Column(2)).GetBytes(0).ToArray(), Is.EqualTo(expected));
            Assert.That(((StringArray)batch.Column(3)).GetString(0), Is.Empty);
        });
    }

    [Test]
    public async Task SqlWithParamsAsync_RefusesTextWithAnUnpairedSurrogate_BeforeAnythingIsSent()
    {
        var state = new FlightSqlTestServer.ServerState();
        await using var app = await FlightSqlTestServer.StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightSqlTestServer.FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        var thrown = Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            using var result = await client.SqlWithParamsAsync(
                "SELECT * FROM notes WHERE title = $1", "note " + High);
        });

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.StartWith("Parameter $1 is not valid Unicode"));
            Assert.That(state.Calls, Is.Empty);
        });
    }
}
