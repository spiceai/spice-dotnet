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
using Apache.Arrow.Arrays;
using Apache.Arrow.Ipc;
using Apache.Arrow.Scalars;
using Apache.Arrow.Types;
using NUnit.Framework;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// Param.FixedSizeBinary and the three interval factories must produce a parameter the client
/// can bind: the value arrives in the parameter batch as the Arrow type the factory names.
/// </summary>
[TestFixture]
public class IntervalAndFixedSizeBinaryParamTest
{
    private static T Bind<T>(object? parameter) where T : class, IArrowArray
    {
        using var batch = ParameterBatch.CreateParameterBatch(new[] { parameter });
        using var stream = new MemoryStream();
        using (var writer = new ArrowStreamWriter(stream, batch.Schema, leaveOpen: true))
        {
            writer.WriteRecordBatch(batch);
            writer.WriteEnd();
        }

        stream.Position = 0;
        using var reader = new ArrowStreamReader(stream);
        var received = reader.ReadNextRecordBatch();
        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Length, Is.EqualTo(1));
        var column = received.Column(0) as T;
        Assert.That(column, Is.Not.Null, $"expected {typeof(T).Name}, got {received.Column(0).GetType().Name}");
        return column!;
    }

    [Test]
    public void FixedSizeBinary_BindsItsBytes()
    {
        var bytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };

        var array = Bind<FixedSizeBinaryArray>(Param.FixedSizeBinary(bytes, 4));

        Assert.That(((FixedSizeBinaryType)array.Data.DataType).ByteWidth, Is.EqualTo(4));
        Assert.That(array.GetBytes(0).ToArray(), Is.EqualTo(bytes));
    }

    [Test]
    public void FixedSizeBinary_SixteenBytes_BindsAUuid()
    {
        var bytes = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff").ToByteArray();

        var array = Bind<FixedSizeBinaryArray>(Param.FixedSizeBinary(bytes, 16));

        Assert.That(array.GetBytes(0).ToArray(), Is.EqualTo(bytes));
    }

    [TestCase(3, 4)]
    [TestCase(5, 4)]
    [TestCase(0, 4)]
    public void FixedSizeBinary_OfAnotherLength_IsRefused(int length, int byteWidth)
    {
        var ex = Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.FixedSizeBinary(new byte[length], byteWidth) }));

        Assert.That(ex!.Message, Does.Contain($"{length} byte"));
        Assert.That(ex.Message, Does.Contain($"FixedSizeBinary({byteWidth})"));
    }

    [Test]
    public void FixedSizeBinary_Null_BindsNull()
    {
        var array = Bind<FixedSizeBinaryArray>(new Param(null, new FixedSizeBinaryType(4)));

        Assert.That(array.IsNull(0), Is.True);
    }

    [TestCase(0)]
    [TestCase(14)]
    [TestCase(-12)]
    [TestCase(int.MaxValue)]
    [TestCase(int.MinValue)]
    public void MonthInterval_BindsItsMonths(int months)
    {
        var array = Bind<YearMonthIntervalArray>(Param.MonthInterval(months));

        Assert.That(array.GetValue(0), Is.EqualTo(new YearMonthInterval(months)));
    }

    [TestCase(0, 0)]
    [TestCase(10, 5000)]
    [TestCase(-1, -500)]
    [TestCase(3, -1)]
    [TestCase(-3, 1)]
    [TestCase(int.MaxValue, int.MinValue)]
    [TestCase(int.MinValue, int.MaxValue)]
    public void DayTimeInterval_BindsItsDaysAndMilliseconds(int days, int milliseconds)
    {
        var array = Bind<DayTimeIntervalArray>(Param.DayTimeInterval(days, milliseconds));

        Assert.That(array.GetValue(0), Is.EqualTo(new DayTimeInterval(days, milliseconds)));
    }

    [TestCase(0, 0, 0L)]
    [TestCase(12, 30, 1_000_000_000L)]
    [TestCase(-1, -2, -3L)]
    [TestCase(int.MaxValue, int.MinValue, long.MaxValue)]
    [TestCase(int.MinValue, int.MaxValue, long.MinValue)]
    public void MonthDayNanoInterval_BindsItsThreeParts(int months, int days, long nanoseconds)
    {
        var array = Bind<MonthDayNanosecondIntervalArray>(Param.MonthDayNanoInterval(months, days, nanoseconds));

        Assert.That(array.GetValue(0), Is.EqualTo(new MonthDayNanosecondInterval(months, days, nanoseconds)));
    }

    [Test]
    public void Interval_AcceptsTheArrowScalarOfItsUnit()
    {
        var yearMonth = Bind<YearMonthIntervalArray>(
            Param.WithType(new YearMonthInterval(7), IntervalType.YearMonth));
        var dayTime = Bind<DayTimeIntervalArray>(
            Param.WithType(new DayTimeInterval(1, 2), IntervalType.DayTime));
        var monthDayNano = Bind<MonthDayNanosecondIntervalArray>(
            Param.WithType(new MonthDayNanosecondInterval(1, 2, 3), IntervalType.MonthDayNanosecond));

        Assert.That(yearMonth.GetValue(0), Is.EqualTo(new YearMonthInterval(7)));
        Assert.That(dayTime.GetValue(0), Is.EqualTo(new DayTimeInterval(1, 2)));
        Assert.That(monthDayNano.GetValue(0), Is.EqualTo(new MonthDayNanosecondInterval(1, 2, 3)));
    }

    [Test]
    public void Interval_Null_BindsNull()
    {
        Assert.That(Bind<YearMonthIntervalArray>(new Param(null, IntervalType.YearMonth)).IsNull(0), Is.True);
        Assert.That(Bind<DayTimeIntervalArray>(new Param(null, IntervalType.DayTime)).IsNull(0), Is.True);
        Assert.That(Bind<MonthDayNanosecondIntervalArray>(new Param(null, IntervalType.MonthDayNanosecond)).IsNull(0), Is.True);
    }

    [Test]
    public void Interval_ValueOfAnotherType_IsRefused()
    {
        Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.WithType("1 month", IntervalType.YearMonth) }));
        Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.WithType(5, IntervalType.DayTime) }));
        Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.WithType(5L, IntervalType.MonthDayNanosecond) }));
    }
}
