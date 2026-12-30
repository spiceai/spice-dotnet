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

using System.Globalization;
using System.Numerics;
using Apache.Arrow;
using Apache.Arrow.Arrays;
using Apache.Arrow.Ipc;
using Apache.Arrow.Scalars;
using Apache.Arrow.Types;
using Spice.Common;

namespace Spice.Params;

/// <summary>
/// Builds the Arrow record batch that carries the parameter values of a parameterized query.
/// </summary>
internal static class ParameterBatch
{
    /// <summary>
    /// Creates a RecordBatch containing the parameter values.
    /// </summary>
    internal static RecordBatch CreateParameterBatch(object?[] parameters)
    {
        var numParams = parameters.Length;
        var fields = new Field[numParams];
        var arrays = new IArrowArray[numParams];

        for (var i = 0; i < numParams; i++)
        {
            var param = parameters[i];
            object? value;
            IArrowType arrowType;

            // Extract value and type from Param or infer
            if (param is Param p)
            {
                value = p.Value;
                arrowType = p.Type ?? InferArrowType(p.Value);
            }
            else
            {
                value = param;
                arrowType = InferArrowType(param);
            }

            var fieldName = $"${i + 1}";
            if (UndefinedTypeProblem(arrowType) is { } problem)
            {
                throw new ArgumentException(
                    $"Parameter {fieldName} has a type Arrow does not define: {problem}", nameof(parameters));
            }
            if (TimeOfDayProblem(value, arrowType) is { } outsideTheDay)
            {
                throw new ArgumentException(
                    $"Parameter {fieldName} is not a time of day: {outsideTheDay}", nameof(parameters));
            }
            if (value is string text && arrowType is StringType or LargeStringType
                && Utf16.IndexOfUnpairedSurrogate(text) is var unpaired and >= 0)
            {
                throw new ArgumentException(
                    $"Parameter {fieldName} is not valid Unicode: it has an unpaired surrogate at index {unpaired}, " +
                    "which UTF-8 cannot encode.",
                    nameof(parameters));
            }
            fields[i] = new Field(fieldName, arrowType, nullable: true);
            arrays[i] = CreateArrowArray(value, arrowType);

            // The builders bind a value they cannot convert as NULL. That is right for a null
            // value only: for any other, the query would run with a value the caller never passed.
            if (value != null && arrays[i].NullCount > 0)
            {
                throw new ArgumentException(
                    $"Parameter {fieldName} is a {value.GetType().Name}, which cannot be bound as {arrowType.Name}. " +
                    "Pass a value of the .NET type that Arrow type takes, as the Param factory methods do.",
                    nameof(parameters));
            }
        }

        var schema = new Schema(fields, null);
        return new RecordBatch(schema, arrays, 1);
    }

    /// <summary>
    /// What is wrong with a parameter type that Arrow does not define, or null for one it does.
    /// </summary>
    private static string? UndefinedTypeProblem(IArrowType arrowType)
    {
        return arrowType switch
        {
            Time32Type { Unit: not (TimeUnit.Second or TimeUnit.Millisecond) } t32 =>
                $"a Time32 parameter holds seconds or milliseconds, not {UnitName(t32.Unit)}. Use Param.Time64 for microseconds or nanoseconds.",
            Time64Type { Unit: not (TimeUnit.Microsecond or TimeUnit.Nanosecond) } t64 =>
                $"a Time64 parameter holds microseconds or nanoseconds, not {UnitName(t64.Unit)}. Use Param.Time32 for seconds or milliseconds.",
            TimestampType { Unit: not (TimeUnit.Second or TimeUnit.Millisecond or TimeUnit.Microsecond or TimeUnit.Nanosecond) } ts =>
                $"a Timestamp parameter has no time unit {UnitName(ts.Unit)}. Use TimeUnit.Second, Millisecond, Microsecond or Nanosecond.",
            Decimal128Type dec128 => DecimalProblem("Decimal128", dec128.Precision, dec128.Scale, 38),
            Decimal256Type dec256 => DecimalProblem("Decimal256", dec256.Precision, dec256.Scale, 76),
            _ => null
        };
    }

    // https://github.com/apache/arrow/blob/main/format/Schema.fbs: a Time value is from 0 up to, not including, 24 hours.
    private static string? TimeOfDayProblem(object? value, IArrowType arrowType)
    {
        var (name, unit, count) = (arrowType, value) switch
        {
            (Time32Type t32, int count32) => ("Time32", t32.Unit, (long)count32),
            (Time64Type t64, long count64) => ("Time64", t64.Unit, count64),
            _ => (null, default(TimeUnit), 0L),
        };
        if (name == null)
        {
            return null;
        }

        var perDay = unit switch
        {
            TimeUnit.Second => 86_400L,
            TimeUnit.Millisecond => 86_400_000L,
            TimeUnit.Microsecond => 86_400_000_000L,
            _ => 86_400_000_000_000L,
        };
        return count >= 0 && count < perDay
            ? null
            : string.Format(
                CultureInfo.InvariantCulture,
                "a {0} parameter holds 0 to {1} {2}, not {3}.", name, perDay - 1, UnitName(unit), count);
    }

    private static string UnitName(TimeUnit unit) => unit switch
    {
        TimeUnit.Second => "seconds",
        TimeUnit.Millisecond => "milliseconds",
        TimeUnit.Microsecond => "microseconds",
        TimeUnit.Nanosecond => "nanoseconds",
        _ => ((int)unit).ToString(CultureInfo.InvariantCulture)
    };

    private static string? DecimalProblem(string name, int precision, int scale, int maxPrecision)
    {
        if (precision < 1 || precision > maxPrecision)
        {
            return $"a {name} parameter has a precision of 1 to {maxPrecision}, not {precision}.";
        }
        if (scale > precision)
        {
            return $"a {name} parameter cannot have a scale ({scale}) greater than its precision ({precision}).";
        }
        return null;
    }

    /// <summary>
    /// Infers the Arrow type from a .NET value.
    /// </summary>
    private static IArrowType InferArrowType(object? value)
    {
        return value switch
        {
            null => new NullType(),
            bool => new BooleanType(),
            sbyte => new Int8Type(),
            byte => new UInt8Type(),
            short => new Int16Type(),
            ushort => new UInt16Type(),
            int => new Int32Type(),
            uint => new UInt32Type(),
            long => new Int64Type(),
            ulong => new UInt64Type(),
            float => new FloatType(),
            double => new DoubleType(),
            decimal dec => InferDecimalType(dec),
            string => new StringType(),
            byte[] => new BinaryType(),
            DateTime => new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc.Id),
            DateTimeOffset => new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc.Id),
            TimeSpan => new Int64Type(), // Duration stored as microseconds in Int64
#if NET6_0_OR_GREATER
            DateOnly => new Date32Type(),
            TimeOnly => new Time64Type(TimeUnit.Microsecond),
            Half => new HalfFloatType(),
#endif
            _ => throw new ArgumentException($"Unsupported parameter type: {value.GetType().FullName}")
        };
    }

    /// <summary>
    /// The Decimal128 type a bare <see cref="decimal"/> binds as: precision 38 and scale 10,
    /// with the scale raised to the value's own when it has more than 10 fractional digits and
    /// lowered when its integer part has more than 28 digits. A <see cref="decimal"/> holds at
    /// most 29 significant digits, so it always fits.
    /// </summary>
    private static Decimal128Type InferDecimalType(decimal value)
    {
        const int precision = 38;
        const int defaultScale = 10;
        int valueScale = (decimal.GetBits(value)[3] >> 16) & 0xFF;
        int integerDigits = 0;
        for (var rest = Math.Abs(decimal.Truncate(value)); rest >= 1m; rest = decimal.Truncate(rest / 10m))
        {
            integerDigits++;
        }
        return new Decimal128Type(precision, Math.Max(valueScale, Math.Min(defaultScale, precision - integerDigits)));
    }

    /// <summary>
    /// Creates an Arrow array containing a single value of the specified type.
    /// </summary>
    private static IArrowArray CreateArrowArray(object? value, IArrowType arrowType)
    {
        return arrowType switch
        {
            NullType => CreateNullArray(),
            BooleanType => CreateBooleanArray(value as bool?),
            Int8Type => CreateInt8Array(value is sbyte sb ? sb : null),
            UInt8Type => CreateUInt8Array(value is byte b ? b : null),
            Int16Type => CreateInt16Array(value is short s ? s : null),
            UInt16Type => CreateUInt16Array(value is ushort us ? us : null),
            Int32Type => CreateInt32Array(ConvertToInt32(value)),
            UInt32Type => CreateUInt32Array(value is uint ui ? ui : null),
            Int64Type => CreateInt64Array(ConvertToInt64(value)),
            UInt64Type => CreateUInt64Array(value is ulong ul ? ul : null),
            FloatType => CreateFloatArray(value is float f ? f : null),
            DoubleType => CreateDoubleArray(value is double d ? d : null),
#if NET8_0_OR_GREATER
            HalfFloatType => CreateHalfFloatArray(value is Half h ? h : null),
#endif
            StringType => CreateStringArray(value as string),
            LargeStringType => ArrowArrayBuilder.BuildLargeString(value as string),
            BinaryType => CreateBinaryArray(value as byte[]),
            LargeBinaryType => ArrowArrayBuilder.BuildLargeBinary(value as byte[]),
            Date32Type => CreateDate32Array(value),
            Date64Type => CreateDate64Array(value),
            Time32Type t32 => CreateTime32Array(value, t32.Unit),
            Time64Type t64 => CreateTime64Array(value, t64.Unit),
            TimestampType ts => CreateTimestampArray(value, ts),
            Decimal128Type dec128 => CreateDecimal128Array(value, dec128),
            Decimal256Type dec256 => CreateDecimal256Array(value, dec256),
            FixedSizeBinaryType fixedSize => CreateFixedSizeBinaryArray(value, fixedSize),
            IntervalType interval => CreateIntervalArray(value, interval),
            _ => throw new ArgumentException($"Unsupported Arrow type: {arrowType.GetType().Name}")
        };
    }

    private static int? ConvertToInt32(object? value)
    {
        return value switch
        {
            int i => i,
            DateTime dt => (int)(dt.Date - new DateTime(1970, 1, 1)).TotalDays,
#if NET6_0_OR_GREATER
            DateOnly dateOnly => dateOnly.DayNumber - new DateOnly(1970, 1, 1).DayNumber,
#endif
            _ => null
        };
    }

    private static long? ConvertToInt64(object? value)
    {
        return value switch
        {
            long l => l,
            TimeSpan ts => ts.Ticks / 10, // Convert to microseconds
            DateTime dt => (long)((dt.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10),
            DateTimeOffset dto => (long)((dto - new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero)).Ticks / 10),
            _ => null
        };
    }

    // ============ Array Builders (delegating to common helper) ============

    private static IArrowArray CreateNullArray() => ArrowArrayBuilder.BuildNull();

    private static IArrowArray CreateBooleanArray(bool? value) => ArrowArrayBuilder.BuildBoolean(value);

    private static IArrowArray CreateInt8Array(sbyte? value) => ArrowArrayBuilder.BuildInt8(value);

    private static IArrowArray CreateUInt8Array(byte? value) => ArrowArrayBuilder.BuildUInt8(value);

    private static IArrowArray CreateInt16Array(short? value) => ArrowArrayBuilder.BuildInt16(value);

    private static IArrowArray CreateUInt16Array(ushort? value) => ArrowArrayBuilder.BuildUInt16(value);

    private static IArrowArray CreateInt32Array(int? value) => ArrowArrayBuilder.BuildInt32(value);

    private static IArrowArray CreateUInt32Array(uint? value) => ArrowArrayBuilder.BuildUInt32(value);

    private static IArrowArray CreateInt64Array(long? value) => ArrowArrayBuilder.BuildInt64(value);

    private static IArrowArray CreateUInt64Array(ulong? value) => ArrowArrayBuilder.BuildUInt64(value);

    private static IArrowArray CreateFloatArray(float? value) => ArrowArrayBuilder.BuildFloat(value);

    private static IArrowArray CreateDoubleArray(double? value) => ArrowArrayBuilder.BuildDouble(value);

#if NET8_0_OR_GREATER
    private static IArrowArray CreateHalfFloatArray(Half? value) => ArrowArrayBuilder.BuildHalfFloat(value);
#endif

    private static IArrowArray CreateStringArray(string? value) => ArrowArrayBuilder.BuildString(value);

    private static IArrowArray CreateBinaryArray(byte[]? value) => ArrowArrayBuilder.BuildBinary(value);

    private static Date32Array CreateDate32Array(object? value)
    {
        var builder = new Date32Array.Builder();
        if (value == null)
        {
            builder.AppendNull();
        }
        else if (value is int daysSinceEpoch)
        {
            // Arrow dates reach past the years a DateTime holds: bind the count itself.
            var days = new ArrowBuffer.Builder<int>(1).Append(daysSinceEpoch).Build();
            return new Date32Array(days, ArrowBuffer.Empty, length: 1, nullCount: 0, offset: 0);
        }
        else if (value is DateTime dt)
        {
            builder.Append(dt);
        }
#if NET6_0_OR_GREATER
        else if (value is DateOnly dateOnly)
        {
            builder.Append(dateOnly.ToDateTime(TimeOnly.MinValue));
        }
#endif
        else
        {
            builder.AppendNull();
        }
        return builder.Build();
    }

    private static Date64Array CreateDate64Array(object? value)
    {
        var builder = new Date64Array.Builder();
        if (value == null)
        {
            builder.AppendNull();
        }
        else if (value is long msSinceEpoch)
        {
            // A Date64 is a whole number of days, so the count is floored to its day, without
            // going through DateTimeOffset: Arrow dates reach past the years it holds.
            const long millisecondsPerDay = 86_400_000L;
            var remainder = msSinceEpoch % millisecondsPerDay;
            if (remainder < 0)
            {
                remainder += millisecondsPerDay;
            }
            if (msSinceEpoch < long.MinValue + remainder)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), msSinceEpoch, "The day of this Date64 value starts before the smallest Int64.");
            }
            var milliseconds = new ArrowBuffer.Builder<long>(1).Append(msSinceEpoch - remainder).Build();
            return new Date64Array(milliseconds, ArrowBuffer.Empty, length: 1, nullCount: 0, offset: 0);
        }
        else if (value is DateTime dt)
        {
            builder.Append(dt);
        }
        else
        {
            builder.AppendNull();
        }
        return builder.Build();
    }

    private static Time32Array CreateTime32Array(object? value, TimeUnit unit)
    {
        var builder = new Time32Array.Builder(new Time32Type(unit));
        if (value is int intValue)
        {
            builder.Append(intValue);
        }
        else
        {
            builder.AppendNull();
        }
        return builder.Build();
    }

    private static Time64Array CreateTime64Array(object? value, TimeUnit unit)
    {
        var builder = new Time64Array.Builder(new Time64Type(unit));
        if (value is long longValue)
        {
            builder.Append(longValue);
        }
#if NET6_0_OR_GREATER
        else if (value is TimeOnly timeOnly)
        {
            long ticks = unit switch
            {
                TimeUnit.Microsecond => timeOnly.Ticks / 10,
                TimeUnit.Nanosecond => timeOnly.Ticks * 100,
                _ => throw new ArgumentException($"Invalid time unit for Time64: {unit}")
            };
            builder.Append(ticks);
        }
#endif
        else
        {
            builder.AppendNull();
        }
        return builder.Build();
    }

    private static TimestampArray CreateTimestampArray(object? value, TimestampType type)
    {
        // A long is already a count of type.Unit since the epoch: bind it as is. Going through
        // DateTimeOffset would round nanoseconds to 100 ns ticks. DateTime and DateTimeOffset use
        // the same checked, flooring conversion as Param.Timestamp: TimestampArray.Builder's own
        // conversion truncates pre-epoch remainders toward the epoch and throws a bare
        // OverflowException outside the nanosecond range.
        long? raw = value switch
        {
            long longValue => longValue,
            DateTime dt => TimestampValue.FromInstant(
                new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero), type.Unit, nameof(value)),
            DateTimeOffset dto => TimestampValue.FromInstant(dto, type.Unit, nameof(value)),
            _ => null,
        };
        if (raw is null)
        {
            return new TimestampArray.Builder(type).AppendNull().Build();
        }
        var values = new ArrowBuffer.Builder<long>(1).Append(raw.Value).Build();
        return new TimestampArray(type, values, ArrowBuffer.Empty, length: 1, nullCount: 0, offset: 0);
    }

    private static Decimal128Array CreateDecimal128Array(object? value, Decimal128Type type)
    {
        if (value is not decimal dec)
        {
            return new Decimal128Array.Builder(type).AppendNull().Build();
        }
        return new Decimal128Array(DecimalData(dec, type));
    }

    private static Decimal256Array CreateDecimal256Array(object? value, Decimal256Type type)
    {
        if (value is not decimal dec)
        {
            return new Decimal256Array.Builder(type).AppendNull().Build();
        }
        return new Decimal256Array(DecimalData(dec, type));
    }

    /// <summary>
    /// One decimal as the integer that, divided by ten to the type's scale, equals the value.
    /// </summary>
    /// <remarks>
    /// The Arrow builders refuse a <see cref="decimal"/> whose own scale is above the type's even
    /// when the extra digits are zeros, and check the precision before they apply the scale, and
    /// for positive values only.
    /// </remarks>
    private static ArrayData DecimalData(decimal value, FixedSizeBinaryType type)
    {
        var (name, precision, scale) = type switch
        {
            Decimal128Type d128 => ("Decimal128", d128.Precision, d128.Scale),
            Decimal256Type d256 => ("Decimal256", d256.Precision, d256.Scale),
            _ => throw new ArgumentException($"Unsupported Arrow type: {type.GetType().Name}"),
        };
        var text = value.ToString(CultureInfo.InvariantCulture);

        var bits = decimal.GetBits(value);
        var unscaled = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        if (bits[3] < 0)
        {
            unscaled = -unscaled;
        }

        var shift = scale - ((bits[3] >> 16) & 0xFF);
        var remainder = BigInteger.Zero;
        unscaled = shift >= 0
            ? unscaled * BigInteger.Pow(10, shift)
            : BigInteger.DivRem(unscaled, BigInteger.Pow(10, -shift), out remainder);
        if (!remainder.IsZero)
        {
            throw new ArgumentException(
                $"{text} cannot be bound as {name}({precision}, {scale}): it has more than {scale} fractional digits. " +
                "Round the value, or use a type with a larger scale.",
                nameof(value));
        }

        var bytes = unscaled.ToByteArray();
        if (BigInteger.Abs(unscaled) >= BigInteger.Pow(10, precision) || bytes.Length > type.ByteWidth)
        {
            throw new ArgumentException(
                $"{text} cannot be bound as {name}({precision}, {scale}): at that scale it has more than {precision} digits. " +
                "Use a type with a larger precision or a smaller scale.",
                nameof(value));
        }

        var buffer = new byte[type.ByteWidth];
        if (unscaled.Sign < 0)
        {
            for (var i = bytes.Length; i < buffer.Length; i++)
            {
                buffer[i] = 0xFF;
            }
        }
        bytes.CopyTo(buffer, 0);
        return new ArrayData(type, length: 1, nullCount: 0, offset: 0, new[] { ArrowBuffer.Empty, new ArrowBuffer(buffer) });
    }

    private static FixedSizeBinaryArray CreateFixedSizeBinaryArray(object? value, FixedSizeBinaryType type)
    {
        var bytes = value as byte[];
        if (bytes != null && bytes.Length != type.ByteWidth)
        {
            throw new ArgumentException(
                $"A {bytes.Length} byte value cannot be bound as FixedSizeBinary({type.ByteWidth}): " +
                $"pass exactly {type.ByteWidth} bytes.",
                nameof(value));
        }

        var isNull = bytes == null;
        var validity = isNull ? new ArrowBuffer(new byte[] { 0 }) : ArrowBuffer.Empty;
        var values = new ArrowBuffer(isNull ? new byte[type.ByteWidth] : (byte[])bytes!.Clone());
        return new FixedSizeBinaryArray(
            new ArrayData(type, length: 1, nullCount: isNull ? 1 : 0, offset: 0, new[] { validity, values }));
    }

    private static IArrowArray CreateIntervalArray(object? value, IntervalType type)
    {
        switch (type.Unit)
        {
            case IntervalUnit.YearMonth:
            {
                YearMonthInterval? interval = value switch
                {
                    int months => new YearMonthInterval(months),
                    YearMonthInterval scalar => scalar,
                    _ => null,
                };
                var builder = new YearMonthIntervalArray.Builder();
                return (interval.HasValue ? builder.Append(interval.Value) : builder.AppendNull()).Build();
            }
            case IntervalUnit.DayTime:
            {
                // Param.DayTimeInterval packs days into the upper 32 bits and milliseconds into the lower.
                DayTimeInterval? interval = value switch
                {
                    long packed => new DayTimeInterval((int)(packed >> 32), unchecked((int)packed)),
                    DayTimeInterval scalar => scalar,
                    _ => null,
                };
                var builder = new DayTimeIntervalArray.Builder();
                return (interval.HasValue ? builder.Append(interval.Value) : builder.AppendNull()).Build();
            }
            case IntervalUnit.MonthDayNanosecond:
            {
                MonthDayNanosecondInterval? interval = value switch
                {
                    ValueTuple<int, int, long> parts => new MonthDayNanosecondInterval(parts.Item1, parts.Item2, parts.Item3),
                    MonthDayNanosecondInterval scalar => scalar,
                    _ => null,
                };
                var builder = new MonthDayNanosecondIntervalArray.Builder();
                return (interval.HasValue ? builder.Append(interval.Value) : builder.AppendNull()).Build();
            }
            default:
                throw new ArgumentException($"Unsupported interval unit: {type.Unit}");
        }
    }
}
