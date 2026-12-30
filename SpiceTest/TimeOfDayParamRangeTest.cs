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
using Apache.Arrow.Types;
using NUnit.Framework;
using Spice;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// An Arrow Time32 or Time64 value is a time of day: from 0 up to, but not including, the count
/// of its unit in 24 hours (Arrow format, Schema.fbs, "Time"). A count outside that is no time
/// of day, a negative one or one given in a finer unit than the type names, and must be refused
/// before anything is sent, with a message that names the parameter.
/// </summary>
[TestFixture]
public class TimeOfDayParamRangeTest
{
    private static IEnumerable<TestCaseData> OutsideTheDay()
    {
        yield return new TestCaseData(Param.Time32(-1, TimeUnit.Second), "0 to 86399 seconds, not -1").SetName("{m}(Time32 -1 s)");
        yield return new TestCaseData(Param.Time32(86_400, TimeUnit.Second), "0 to 86399 seconds, not 86400").SetName("{m}(Time32 86400 s)");
        yield return new TestCaseData(Param.Time32(-1, TimeUnit.Millisecond), "0 to 86399999 milliseconds, not -1").SetName("{m}(Time32 -1 ms)");
        yield return new TestCaseData(Param.Time32(86_400_000, TimeUnit.Millisecond), "0 to 86399999 milliseconds, not 86400000").SetName("{m}(Time32 86400000 ms)");
        yield return new TestCaseData(Param.Time64(-1L, TimeUnit.Microsecond), "0 to 86399999999 microseconds, not -1").SetName("{m}(Time64 -1 us)");
        yield return new TestCaseData(Param.Time64(86_400_000_000L, TimeUnit.Microsecond), "0 to 86399999999 microseconds, not 86400000000").SetName("{m}(Time64 86400000000 us)");
        // 12:00 in nanoseconds, passed as microseconds.
        yield return new TestCaseData(Param.Time64(43_200_000_000_000L, TimeUnit.Microsecond), "0 to 86399999999 microseconds, not 43200000000000").SetName("{m}(Time64 noon in ns as us)");
        yield return new TestCaseData(Param.Time64(-1L, TimeUnit.Nanosecond), "0 to 86399999999999 nanoseconds, not -1").SetName("{m}(Time64 -1 ns)");
        yield return new TestCaseData(Param.Time64(86_400_000_000_000L, TimeUnit.Nanosecond), "0 to 86399999999999 nanoseconds, not 86400000000000").SetName("{m}(Time64 86400000000000 ns)");
        yield return new TestCaseData(Param.WithType(90_000, new Time32Type(TimeUnit.Second)), "0 to 86399 seconds, not 90000").SetName("{m}(WithType Time32 90000 s)");
        yield return new TestCaseData(Param.WithType(long.MaxValue, new Time64Type(TimeUnit.Nanosecond)), "0 to 86399999999999 nanoseconds").SetName("{m}(WithType Time64 Int64 max ns)");
    }

    [TestCaseSource(nameof(OutsideTheDay))]
    public void ACountOutsideTheDay_IsRefused(Param param, string expected)
    {
        var thrown = Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { 1L, param }));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.StartWith("Parameter $2 is not a time of day"));
            Assert.That(thrown.Message, Does.Contain(expected));
        });
    }

    [TestCase(0, TimeUnit.Second)]
    [TestCase(86_399, TimeUnit.Second)]
    [TestCase(0, TimeUnit.Millisecond)]
    [TestCase(86_399_999, TimeUnit.Millisecond)]
    public void Time32_WithinTheDay_BindsTheCountAsGiven(int value, TimeUnit unit)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { Param.Time32(value, unit) });

        Assert.That(((Time32Array)batch.Column(0)).GetValue(0), Is.EqualTo(value));
    }

    [TestCase(0L, TimeUnit.Microsecond)]
    [TestCase(86_399_999_999L, TimeUnit.Microsecond)]
    [TestCase(0L, TimeUnit.Nanosecond)]
    [TestCase(86_399_999_999_999L, TimeUnit.Nanosecond)]
    public void Time64_WithinTheDay_BindsTheCountAsGiven(long value, TimeUnit unit)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { Param.Time64(value, unit) });

        Assert.That(((Time64Array)batch.Column(0)).GetValue(0), Is.EqualTo(value));
    }

    [Test]
    public void TheLastTickOfADay_StillBinds()
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[]
        {
            TimeOnly.MaxValue,
            Param.Time64(TimeOnly.MaxValue, TimeUnit.Nanosecond),
            Param.WithType(null, new Time32Type(TimeUnit.Second)),
        });

        Assert.Multiple(() =>
        {
            Assert.That(((Time64Array)batch.Column(0)).GetValue(0), Is.EqualTo(86_399_999_999L));
            Assert.That(((Time64Array)batch.Column(1)).GetValue(0), Is.EqualTo(86_399_999_999_900L));
            Assert.That(batch.Column(2).NullCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task SqlWithParamsAsync_RefusesACountOutsideTheDay_BeforeAnythingIsSent()
    {
        var state = new FlightSqlTestServer.ServerState();
        await using var app = await FlightSqlTestServer.StartServerAsync(state);
        using var client = new SpiceClientBuilder()
            .WithFlightAddress(FlightSqlTestServer.FlightAddress(app))
            .WithMaxRetries(0)
            .Build();

        // 12:00 in nanoseconds, passed as microseconds.
        var thrown = Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            using var result = await client.SqlWithParamsAsync(
                "SELECT * FROM shifts WHERE starts_at < $1", Param.Time64(43_200_000_000_000L, TimeUnit.Microsecond));
        });

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.StartWith("Parameter $1 is not a time of day"));
            Assert.That(state.Calls, Is.Empty);
        });
    }
}
