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

using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Types;
using Spice;
using Spice.Params;

namespace SpiceTest;

/// <summary>
/// <see cref="Param.LargeString"/> and <see cref="Param.LargeBinary"/> must bind arrays in the
/// Arrow variable-size binary layout with 64-bit offsets. The expected buffers come from the
/// Arrow columnar format specification, "Variable-size Binary Layout": an offsets buffer of
/// length + 1 signed 64-bit little-endian integers for the Large types, starting at 0 and
/// ending at the total data length, followed by the data buffer.
/// </summary>
[TestFixture]
public class LargeOffsetParamTest
{
    private static readonly byte[] ThreeBytes = { 1, 2, 3 };
    private static readonly long[] OffsetsOfNoBytes = { 0L, 0L };
    private static readonly long[] OffsetsOfThreeBytes = { 0L, 3L };
    private static readonly long[] OffsetsOfSixBytes = { 0L, 6L };

    private static readonly MethodInfo CreateParameterBatch = typeof(SpiceClient).Assembly.GetTypes()
        .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
        .Single(m => m.Name == "CreateParameterBatch");

    private static RecordBatch Bind(params object?[] parameters)
    {
        try
        {
            return (RecordBatch)CreateParameterBatch.Invoke(null, new object[] { parameters })!;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            throw e.InnerException;
        }
    }

    private static long[] ReadInt64s(ArrowBuffer buffer, int count)
    {
        var values = new long[count];
        for (var i = 0; i < count; i++)
        {
            values[i] = BinaryPrimitives.ReadInt64LittleEndian(buffer.Span.Slice(i * sizeof(long), sizeof(long)));
        }

        return values;
    }

    [Test]
    public void LargeString_IsBoundWith64BitOffsets()
    {
        // "héllo" is 6 bytes of UTF-8: the offsets count bytes, not characters.
        using var batch = Bind(Param.LargeString("héllo"));
        var column = batch.Column(0);
        var data = column.Data;

        Assert.Multiple(() =>
        {
            Assert.That(data.DataType, Is.InstanceOf<LargeStringType>());
            Assert.That(column, Is.InstanceOf<LargeStringArray>());
            Assert.That(data.Length, Is.EqualTo(1));
            Assert.That(data.NullCount, Is.EqualTo(0));
            Assert.That(data.Buffers, Has.Length.EqualTo(3), "validity, offsets, data");
            Assert.That(data.Buffers[1].Length, Is.GreaterThanOrEqualTo(2 * sizeof(long)), "length + 1 offsets of 8 bytes each");
        });
        Assert.Multiple(() =>
        {
            Assert.That(ReadInt64s(data.Buffers[1], 2), Is.EqualTo(OffsetsOfSixBytes));
            Assert.That(data.Buffers[2].Span.Slice(0, 6).ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes("héllo")));
            Assert.That(((LargeStringArray)column).GetString(0), Is.EqualTo("héllo"));
        });
    }

    [Test]
    public void LargeBinary_IsBoundWith64BitOffsets()
    {
        var bytes = ThreeBytes;
        using var batch = Bind(Param.LargeBinary(bytes));
        var column = batch.Column(0);
        var data = column.Data;

        Assert.Multiple(() =>
        {
            Assert.That(data.DataType, Is.InstanceOf<LargeBinaryType>());
            Assert.That(column, Is.InstanceOf<LargeBinaryArray>());
            Assert.That(data.Length, Is.EqualTo(1));
            Assert.That(data.NullCount, Is.EqualTo(0));
            Assert.That(data.Buffers, Has.Length.EqualTo(3), "validity, offsets, data");
            Assert.That(data.Buffers[1].Length, Is.GreaterThanOrEqualTo(2 * sizeof(long)), "length + 1 offsets of 8 bytes each");
        });
        Assert.Multiple(() =>
        {
            Assert.That(ReadInt64s(data.Buffers[1], 2), Is.EqualTo(OffsetsOfThreeBytes));
            Assert.That(data.Buffers[2].Span.Slice(0, 3).ToArray(), Is.EqualTo(bytes));
            Assert.That(((LargeBinaryArray)column).GetBytes(0).ToArray(), Is.EqualTo(bytes));
        });
    }

    [Test]
    public void LargeString_Empty_HasTwoZeroOffsets()
    {
        using var batch = Bind(Param.LargeString(string.Empty));
        var data = batch.Column(0).Data;

        Assert.Multiple(() =>
        {
            Assert.That(data.DataType, Is.InstanceOf<LargeStringType>());
            Assert.That(data.NullCount, Is.EqualTo(0));
        });
        Assert.That(ReadInt64s(data.Buffers[1], 2), Is.EqualTo(OffsetsOfNoBytes));
    }

    [Test]
    public void LargeString_Null_IsOneNullSlot()
    {
        using var batch = Bind(new Param(null, new LargeStringType()));
        var column = batch.Column(0);

        Assert.Multiple(() =>
        {
            Assert.That(column.Data.DataType, Is.InstanceOf<LargeStringType>());
            Assert.That(column.Length, Is.EqualTo(1));
            Assert.That(column.NullCount, Is.EqualTo(1));
            Assert.That(column.IsNull(0), Is.True);
        });
        Assert.That(ReadInt64s(column.Data.Buffers[1], 2), Is.EqualTo(OffsetsOfNoBytes));
    }
}
