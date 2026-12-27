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
using Apache.Arrow.Types;
using NUnit.Framework;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// An Arrow date has no time zone: a DateTime bound as Date64 is the calendar date it shows,
/// in milliseconds since the epoch, as it is when bound as Date32 or through Param.Date64.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Date64ParamTest
{
    private const long MillisecondsPerDay = 86_400_000L;

    // 2024-03-05 is 19787 days after 1970-01-01.
    private const long March5th2024 = 19787L * MillisecondsPerDay;

    private string? _originalTimeZone;

    [OneTimeSetUp]
    public void RememberTimeZone() => _originalTimeZone = Environment.GetEnvironmentVariable("TZ");

    [OneTimeTearDown]
    public void RestoreTimeZone() => SetLocalTimeZone(_originalTimeZone);

    // .NET reads TZ on Linux and macOS. On Windows the machine's own zone stays in use.
    private static void SetLocalTimeZone(string? timeZone)
    {
        Environment.SetEnvironmentVariable("TZ", timeZone);
        TimeZoneInfo.ClearCachedData();
    }

    private static long BindDate64(Param parameter)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { parameter });
        var column = batch.Column(0) as Date64Array;
        Assert.That(column, Is.Not.Null, $"expected Date64Array, got {batch.Column(0).GetType().Name}");
        return column!.GetValue(0)!.Value;
    }

    private static int BindDate32(Param parameter)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { parameter });
        return ((Date32Array)batch.Column(0)).GetValue(0)!.Value;
    }

    private static IEnumerable<TestCaseData> DatesAndZones()
    {
        var zones = new[] { "America/Los_Angeles", "UTC", "Asia/Tokyo", "Pacific/Auckland" };
        var kinds = new[] { DateTimeKind.Unspecified, DateTimeKind.Local, DateTimeKind.Utc };
        foreach (var zone in zones)
        {
            foreach (var kind in kinds)
            {
                yield return new TestCaseData(zone, new DateTime(2024, 3, 5, 0, 0, 0, kind))
                    .SetArgDisplayNames(zone, $"00:00 {kind}");
                yield return new TestCaseData(zone, new DateTime(2024, 3, 5, 23, 30, 0, kind))
                    .SetArgDisplayNames(zone, $"23:30 {kind}");
            }
        }
    }

    [TestCaseSource(nameof(DatesAndZones))]
    public void DateTime_BindsTheDateItShows_AsDate64AndAsDate32(string zone, DateTime date)
    {
        SetLocalTimeZone(zone);

        var typed = BindDate64(Param.WithType(date, new Date64Type()));
        var factory = BindDate64(Param.Date64(date));
        var date32 = BindDate32(Param.WithType(date, new Date32Type()));

        Assert.Multiple(() =>
        {
            Assert.That(typed, Is.EqualTo(March5th2024), "Param.WithType(date, Date64Type)");
            Assert.That(factory, Is.EqualTo(March5th2024), "Param.Date64(date)");
            Assert.That(date32, Is.EqualTo(19787), "Param.WithType(date, Date32Type)");
        });
    }
}
