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

using Apache.Arrow.Types;
using NUnit.Framework;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// Arrow defines Time32 in seconds and milliseconds, Time64 in microseconds and nanoseconds,
/// and a decimal with a precision of 1 to 38 (Decimal128) or 1 to 76 (Decimal256) and a scale
/// no greater than the precision. A parameter given any other type must be refused before
/// anything is sent, with a message that names the parameter.
/// </summary>
[TestFixture]
public class UndefinedParamTypeTest
{
    private static IEnumerable<TestCaseData> Undefined()
    {
        yield return new TestCaseData(1, new Time32Type(TimeUnit.Microsecond), "Use Param.Time64").SetName("{m}(Time32 in microseconds)");
        yield return new TestCaseData(1, new Time32Type(TimeUnit.Nanosecond), "Use Param.Time64").SetName("{m}(Time32 in nanoseconds)");
        yield return new TestCaseData(1L, new Time64Type(TimeUnit.Second), "Use Param.Time32").SetName("{m}(Time64 in seconds)");
        yield return new TestCaseData(1L, new Time64Type(TimeUnit.Millisecond), "Use Param.Time32").SetName("{m}(Time64 in milliseconds)");
        yield return new TestCaseData(null, new Time32Type(TimeUnit.Microsecond), "Use Param.Time64").SetName("{m}(NULL of Time32 in microseconds)");
        yield return new TestCaseData(1, new Time32Type((TimeUnit)9), "not 9").SetName("{m}(Time32 with an unknown unit)");
        yield return new TestCaseData(1L, new TimestampType((TimeUnit)9, "UTC"), "no time unit 9").SetName("{m}(Timestamp with an unknown unit)");
        yield return new TestCaseData(1.5m, new Decimal128Type(50, 2), "precision of 1 to 38, not 50").SetName("{m}(Decimal128 precision 50)");
        yield return new TestCaseData(0m, new Decimal128Type(0, 0), "precision of 1 to 38, not 0").SetName("{m}(Decimal128 precision 0)");
        yield return new TestCaseData(0.000000001m, new Decimal128Type(5, 9), "scale (9) greater than its precision (5)").SetName("{m}(Decimal128 scale above precision)");
        yield return new TestCaseData(null, new Decimal128Type(50, 2), "precision of 1 to 38, not 50").SetName("{m}(NULL of Decimal128 precision 50)");
        yield return new TestCaseData(1.5m, new Decimal256Type(77, 2), "precision of 1 to 76, not 77").SetName("{m}(Decimal256 precision 77)");
        yield return new TestCaseData(0.000000001m, new Decimal256Type(5, 9), "scale (9) greater than its precision (5)").SetName("{m}(Decimal256 scale above precision)");
    }

    [TestCaseSource(nameof(Undefined))]
    public void ATypeArrowDoesNotDefine_IsRefused(object? value, IArrowType type, string expected)
    {
        var thrown = Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { 1L, new Param(value, type) }));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.StartWith("Parameter $2 has a type Arrow does not define"));
            Assert.That(thrown.Message, Does.Contain(expected));
        });
    }

    private static IEnumerable<TestCaseData> Defined()
    {
        yield return new TestCaseData(Param.Time32(1, TimeUnit.Second)).SetName("{m}(Time32 in seconds)");
        yield return new TestCaseData(Param.Time32(1, TimeUnit.Millisecond)).SetName("{m}(Time32 in milliseconds)");
        yield return new TestCaseData(Param.Time64(1L, TimeUnit.Microsecond)).SetName("{m}(Time64 in microseconds)");
        yield return new TestCaseData(Param.Time64(1L, TimeUnit.Nanosecond)).SetName("{m}(Time64 in nanoseconds)");
        yield return new TestCaseData(Param.Timestamp(1L, TimeUnit.Second)).SetName("{m}(Timestamp in seconds)");
        yield return new TestCaseData(Param.Decimal128(1.5m, 38, 2)).SetName("{m}(Decimal128 precision 38)");
        yield return new TestCaseData(Param.Decimal128(0.12345m, 5, 5)).SetName("{m}(Decimal128 scale equal to precision)");
        yield return new TestCaseData(Param.Decimal128(1000m, 5, -3)).SetName("{m}(Decimal128 negative scale)");
        yield return new TestCaseData(Param.Decimal256(1.5m, 76, 2)).SetName("{m}(Decimal256 precision 76)");
        yield return new TestCaseData(Param.Decimal128(1.5m)).SetName("{m}(Decimal128 defaults)");
        yield return new TestCaseData(Param.Decimal256(1.5m)).SetName("{m}(Decimal256 defaults)");
    }

    [TestCaseSource(nameof(Defined))]
    public void ATypeArrowDefines_StillBinds(Param param)
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { param });

        Assert.That(batch.Column(0).NullCount, Is.Zero);
    }
}
