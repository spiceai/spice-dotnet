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
using NUnit.Framework;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// Param.Date32(int) and Param.Date64(long) take the Arrow value itself, a count of days or
/// milliseconds since the epoch. Arrow dates reach past the years 1 to 9999 that a DateTime
/// holds, so the count is bound without going through one. A Date64 is floored to its day.
/// </summary>
[TestFixture]
public class DateParamRangeTest
{
    private const long MillisecondsPerDay = 86_400_000L;

    private static int BindDate32(Param parameter)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { parameter });
        return ((Date32Array)batch.Column(0)).GetValue(0)!.Value;
    }

    private static long BindDate64(Param parameter)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { parameter });
        return ((Date64Array)batch.Column(0)).GetValue(0)!.Value;
    }

    // 2932897 is 10000-01-01 and -719163 is 0000-12-31, the first days a DateTime cannot hold.
    [TestCase(0)]
    [TestCase(19787)]
    [TestCase(-1)]
    [TestCase(2932896)]
    [TestCase(2932897)]
    [TestCase(-719162)]
    [TestCase(-719163)]
    [TestCase(-719529)]
    [TestCase(int.MaxValue)]
    [TestCase(int.MinValue)]
    public void Date32_BindsTheDayCountAsGiven(int days)
    {
        Assert.That(BindDate32(Param.Date32(days)), Is.EqualTo(days));
    }

    [TestCase(0L, 0L)]
    [TestCase(19787L * MillisecondsPerDay, 19787L * MillisecondsPerDay)]
    [TestCase(-1L * MillisecondsPerDay, -1L * MillisecondsPerDay)]
    [TestCase(2932897L * MillisecondsPerDay, 2932897L * MillisecondsPerDay)]
    [TestCase(-719529L * MillisecondsPerDay, -719529L * MillisecondsPerDay)]
    [TestCase(19787L * MillisecondsPerDay + 3_600_000L, 19787L * MillisecondsPerDay)]
    [TestCase(-1L, -1L * MillisecondsPerDay)]
    [TestCase(2932897L * MillisecondsPerDay + 1L, 2932897L * MillisecondsPerDay)]
    [TestCase(-719529L * MillisecondsPerDay - 1L, -719530L * MillisecondsPerDay)]
    [TestCase(long.MaxValue, 106751991167L * MillisecondsPerDay)]
    [TestCase(-106751991167L * MillisecondsPerDay, -106751991167L * MillisecondsPerDay)]
    public void Date64_BindsTheDayOfTheMillisecondCount(long milliseconds, long expected)
    {
        Assert.That(BindDate64(Param.Date64(milliseconds)), Is.EqualTo(expected));
    }

    [TestCase(long.MinValue)]
    [TestCase(-106751991167L * MillisecondsPerDay - 1L)]
    public void Date64_RefusesACountWhoseDayStartsBelowInt64(long milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BindDate64(Param.Date64(milliseconds)));
    }
}
