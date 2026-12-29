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
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// Param.Date64 binds the calendar date a DateTime shows, whatever its time of day: a Date64 is
/// a whole number of days, in milliseconds since the epoch.
/// </summary>
[TestFixture]
public class Date64EndOfDayParamTest
{
    private const long MillisecondsPerDay = 86_400_000L;

    private static long BindDate64(Param parameter)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { parameter });
        return ((Date64Array)batch.Column(0)).GetValue(0)!.Value;
    }

    // Days from 1970-01-01 to each date.
    [TestCase(1965, 3, 4, -1764)]
    [TestCase(1970, 1, 1, 0)]
    [TestCase(2024, 3, 5, 19787)]
    [TestCase(2026, 12, 28, 20815)]
    [TestCase(9999, 12, 31, 2932896)]
    public void LastTickOfADay_BindsThatDay(int year, int month, int day, int daysSinceEpoch)
    {
        var endOfDay = new DateTime(year, month, day).AddTicks(TimeSpan.TicksPerDay - 1);

        Assert.That(BindDate64(Param.Date64(endOfDay)), Is.EqualTo(daysSinceEpoch * MillisecondsPerDay));
    }

    [Test]
    public void DateTimeMaxValue_BindsTheLastDayOfYear9999()
    {
        Assert.That(BindDate64(Param.Date64(DateTime.MaxValue)), Is.EqualTo(2932896 * MillisecondsPerDay));
    }

    [TestCase(1965, 3, 4, -1764)]
    [TestCase(2024, 3, 5, 19787)]
    public void StartAndMiddleOfADay_BindThatDay(int year, int month, int day, int daysSinceEpoch)
    {
        var midnight = new DateTime(year, month, day);

        Assert.Multiple(() =>
        {
            Assert.That(BindDate64(Param.Date64(midnight)), Is.EqualTo(daysSinceEpoch * MillisecondsPerDay));
            Assert.That(BindDate64(Param.Date64(midnight.AddHours(12))), Is.EqualTo(daysSinceEpoch * MillisecondsPerDay));
        });
    }
}
