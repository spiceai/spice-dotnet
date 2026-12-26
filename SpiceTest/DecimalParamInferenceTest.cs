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
/// A <see cref="decimal"/> passed as a query parameter without a <see cref="Param"/> wrapper
/// must bind as exactly the value given, whatever its scale and size.
/// </summary>
[TestFixture]
public class DecimalParamInferenceTest
{
    private static IEnumerable<TestCaseData> Decimals()
    {
        yield return new TestCaseData(0m).SetName("{m}(zero)");
        yield return new TestCaseData(99.99m).SetName("{m}(2 fractional digits)");
        yield return new TestCaseData(-1234567890.0123456789m).SetName("{m}(10 fractional digits)");
        yield return new TestCaseData(0.12345678901m).SetName("{m}(11 fractional digits)");
        yield return new TestCaseData(-0.000000000001m).SetName("{m}(12 fractional digits, negative)");
        yield return new TestCaseData(1.2345678901234567890123456789m).SetName("{m}(28 fractional digits)");
        yield return new TestCaseData(0.0000000000000000000000000001m).SetName("{m}(smallest positive decimal)");
        yield return new TestCaseData(12345678901234567890123456789m).SetName("{m}(29 integer digits)");
        yield return new TestCaseData(1234567890123456789012345678.9m).SetName("{m}(28 integer digits and 1 fractional)");
        yield return new TestCaseData(decimal.MaxValue).SetName("{m}(decimal.MaxValue)");
        yield return new TestCaseData(decimal.MinValue).SetName("{m}(decimal.MinValue)");
    }

    [TestCaseSource(nameof(Decimals))]
    public void AnInferredDecimal_BindsExactly(decimal value)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { value });

        var column = (Decimal128Array)batch.Column(0);
        var type = (Decimal128Type)column.Data.DataType;
        Assert.That(column.NullCount, Is.Zero);
        var bound = new BigInteger(column.ValueBuffer.Span.Slice(0, 16).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(bound, Is.EqualTo(Unscaled(value) * BigInteger.Pow(10, type.Scale - Scale(value))));
            Assert.That(BigInteger.Abs(bound), Is.LessThan(BigInteger.Pow(10, type.Precision)));
        });
    }

    [Test]
    public void AnInferredDecimal_KeepsTheDefaultTypeWhenTheValueFitsIt()
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { 99.99m });

        var type = (Decimal128Type)batch.Schema.GetFieldByIndex(0).DataType;
        Assert.Multiple(() =>
        {
            Assert.That(type.Precision, Is.EqualTo(38));
            Assert.That(type.Scale, Is.EqualTo(10));
        });
    }

    [Test]
    public void AnExplicitDecimalType_IsNotChanged()
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { Param.Decimal128(100.00m, 10, 2) });

        var type = (Decimal128Type)batch.Schema.GetFieldByIndex(0).DataType;
        Assert.Multiple(() =>
        {
            Assert.That(type.Precision, Is.EqualTo(10));
            Assert.That(type.Scale, Is.EqualTo(2));
        });
    }

    private static int Scale(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0xFF;

    /// <summary>The integer a decimal holds before its scale is applied.</summary>
    private static BigInteger Unscaled(decimal value)
    {
        var bits = decimal.GetBits(value);
        var magnitude = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return bits[3] < 0 ? -magnitude : magnitude;
    }
}
