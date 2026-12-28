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

using System.Numerics;
using Apache.Arrow;
using Apache.Arrow.Types;
using NUnit.Framework;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// A <see cref="decimal"/> bound with <see cref="Param.Decimal128"/> or
/// <see cref="Param.Decimal256"/> is sent as the integer that, divided by ten to the type's
/// scale, equals the value. A value the type holds exactly must bind, however many trailing
/// zeros the <see cref="decimal"/> carries, and one it cannot hold must be refused.
/// </summary>
[TestFixture]
public class ExplicitDecimalParamTest
{
    private static IEnumerable<TestCaseData> Exact()
    {
        yield return new TestCaseData(100.00m, 10, 2, 10000L).SetName("{m}(100.00 at scale 2)");
        yield return new TestCaseData(1.10m, 38, 1, 11L).SetName("{m}(1.10 at scale 1)");
        yield return new TestCaseData(19.990m, 10, 2, 1999L).SetName("{m}(19.990 at scale 2)");
        yield return new TestCaseData(12.5000m, 18, 2, 1250L).SetName("{m}(12.5000 at scale 2)");
        yield return new TestCaseData(-0.5000m, 5, 1, -5L).SetName("{m}(-0.5000 at scale 1)");
        yield return new TestCaseData(7.000m, 5, 0, 7L).SetName("{m}(7.000 at scale 0)");
        yield return new TestCaseData(0.000m, 5, 0, 0L).SetName("{m}(0.000 at scale 0)");
        yield return new TestCaseData(99999m, 5, 0, 99999L).SetName("{m}(99999 at precision 5)");
        yield return new TestCaseData(-99999m, 5, 0, -99999L).SetName("{m}(-99999 at precision 5)");
        yield return new TestCaseData(-1.5m, 38, 10, -15000000000L).SetName("{m}(-1.5 at scale 10)");
    }

    [TestCaseSource(nameof(Exact))]
    public void Decimal128_BindsAValueTheTypeHoldsExactly(decimal value, int precision, int scale, long unscaled)
    {
        using var batch = ParameterBatch.CreateParameterBatch(
            new object?[] { Param.Decimal128(value, precision, scale) });

        var column = (Decimal128Array)batch.Column(0);
        Assert.Multiple(() =>
        {
            Assert.That(column.NullCount, Is.Zero);
            Assert.That(new BigInteger(column.ValueBuffer.Span.Slice(0, 16).ToArray()), Is.EqualTo(new BigInteger(unscaled)));
        });
    }

    [TestCaseSource(nameof(Exact))]
    public void Decimal256_BindsAValueTheTypeHoldsExactly(decimal value, int precision, int scale, long unscaled)
    {
        using var batch = ParameterBatch.CreateParameterBatch(
            new object?[] { Param.Decimal256(value, precision, scale) });

        var column = (Decimal256Array)batch.Column(0);
        Assert.Multiple(() =>
        {
            Assert.That(column.NullCount, Is.Zero);
            Assert.That(new BigInteger(column.ValueBuffer.Span.Slice(0, 32).ToArray()), Is.EqualTo(new BigInteger(unscaled)));
        });
    }

    private static IEnumerable<TestCaseData> Unrepresentable()
    {
        yield return new TestCaseData(1.239m, 38, 2).SetName("{m}(1.239 at scale 2)");
        yield return new TestCaseData(12345m, 5, 2).SetName("{m}(12345 as (5, 2))");
        yield return new TestCaseData(123456m, 5, 0).SetName("{m}(123456 as (5, 0))");
        yield return new TestCaseData(-123456m, 5, 0).SetName("{m}(-123456 as (5, 0))");
    }

    [TestCaseSource(nameof(Unrepresentable))]
    public void Decimal128_RefusesAValueTheTypeCannotHold(decimal value, int precision, int scale)
    {
        Assert.That(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.Decimal128(value, precision, scale) }),
            Throws.InstanceOf<ArgumentException>());
    }

    [TestCaseSource(nameof(Unrepresentable))]
    public void Decimal256_RefusesAValueTheTypeCannotHold(decimal value, int precision, int scale)
    {
        Assert.That(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.Decimal256(value, precision, scale) }),
            Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void Decimal128_RefusesAValueWithMoreDigitsThanTheDefaultTypeHolds()
    {
        Assert.That(
            () => ParameterBatch.CreateParameterBatch(new object?[] { Param.Decimal128(decimal.MaxValue) }),
            Throws.InstanceOf<ArgumentException>());
    }
}
