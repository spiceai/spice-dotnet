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
using Spice;
using Spice.Params;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// A parameter given with an Arrow type must hold a value that type can carry. A value of
/// another .NET type cannot be bound, and must be refused before anything is sent: binding it
/// as NULL would run the query with a value the caller never passed.
/// </summary>
[TestFixture]
public class ParamTypeMismatchTest
{
    private static IEnumerable<TestCaseData> Mismatches()
    {
        yield return new TestCaseData("abc", new Int32Type()).SetName("{m}(string as Int32)");
        yield return new TestCaseData(5, new Int64Type()).SetName("{m}(int as Int64)");
        yield return new TestCaseData(5L, new Int32Type()).SetName("{m}(long as Int32)");
        yield return new TestCaseData(5, new StringType()).SetName("{m}(int as String)");
        yield return new TestCaseData(5, new LargeStringType()).SetName("{m}(int as LargeString)");
        yield return new TestCaseData("abc", new BinaryType()).SetName("{m}(string as Binary)");
        yield return new TestCaseData(1.5f, new DoubleType()).SetName("{m}(float as Double)");
        yield return new TestCaseData(1.5, new FloatType()).SetName("{m}(double as Float)");
        yield return new TestCaseData(1, new BooleanType()).SetName("{m}(int as Boolean)");
        yield return new TestCaseData(1.5, new Decimal128Type(10, 2)).SetName("{m}(double as Decimal128)");
        yield return new TestCaseData(1.5, new Decimal256Type(40, 2)).SetName("{m}(double as Decimal256)");
        yield return new TestCaseData("2024-01-01", new Date32Type()).SetName("{m}(string as Date32)");
        yield return new TestCaseData("2024-01-01", new Date64Type()).SetName("{m}(string as Date64)");
        yield return new TestCaseData("12:00", new Time32Type(TimeUnit.Second)).SetName("{m}(string as Time32)");
        yield return new TestCaseData("12:00", new Time64Type(TimeUnit.Microsecond)).SetName("{m}(string as Time64)");
        yield return new TestCaseData("2024-01-01", new TimestampType(TimeUnit.Microsecond, "UTC")).SetName("{m}(string as Timestamp)");
        yield return new TestCaseData("abc", new NullType()).SetName("{m}(string as Null)");
    }

    [TestCaseSource(nameof(Mismatches))]
    public void AValueTheTypeCannotCarry_IsRefused(object value, IArrowType type)
    {
        var thrown = Assert.Throws<ArgumentException>(
            () => ParameterBatch.CreateParameterBatch(new object?[] { 1L, new Param(value, type) }));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Does.Contain("$2"), "the message names the parameter");
            Assert.That(thrown.Message, Does.Contain(value.GetType().Name));
        });
    }

    [Test]
    public void ANullValue_WithAType_IsStillBoundAsNull()
    {
        using var batch = ParameterBatch.CreateParameterBatch(new object?[] { new Param(null, new Int32Type()) });

        Assert.That(batch.Column(0).NullCount, Is.EqualTo(1));
    }

    [Test]
    public async Task AMismatchedParameter_IsRefusedByAQuery_BeforeAnythingIsSent()
    {
        var state = new ServerState();
        await using var app = await StartServerAsync(state);
        using var client = new SpiceClientBuilder().WithFlightAddress(FlightAddress(app)).WithMaxRetries(0).Build();

        Assert.That(
            () => client.SqlWithParamsAsync("SELECT $1", new Param("abc", new Int32Type())),
            Throws.InstanceOf<ArgumentException>());
        Assert.That(state.Calls, Is.Empty);
    }
}
