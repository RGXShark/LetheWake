using System.Globalization;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Transforms;

/// <summary>Wire-independent, invariant values shared by conversions and the source-side checksum.</summary>
internal static class TransformValue
{
    private static readonly CultureInfo s_invariant = CultureInfo.InvariantCulture;
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private static readonly string[] s_dateTimes =
        ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFF"];

    public static void ValidateSchema(ColumnSchema column)
    {
        if (!Enum.IsDefined(column.CanonicalType) || column.MaxLength is <= 0 ||
            column.CanonicalType == CanonicalType.Decimal &&
            (column.Precision is not (>= 1 and <= 38) || column.Scale is not (>= 0 and <= 38) ||
             column.Scale > column.Precision))
        {
            throw new InvalidOperationException("transform_schema_invalid");
        }
        if (column.CanonicalType == CanonicalType.DateTime &&
            (column.Scale is < 0 or > 6 || column.NativeType.Contains("TIME ZONE", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("transform_timestamp_unsupported");
        }
    }

    public static void Validate(object? value, ColumnSchema column)
    {
        if (value is null or DBNull)
        {
            if (!column.Nullable) throw new InvalidOperationException("transform_null_not_allowed");
            return;
        }
        // Ordinary validations do not require formatting a new string on every step.
        switch (column.CanonicalType)
        {
            case CanonicalType.String when value is string text:
                s_utf8.GetByteCount(text);
                if (column.MaxLength is { } max && text.Length > max && text.EnumerateRunes().Count() > max)
                    throw new InvalidOperationException("transform_value_too_long");
                return;
            case CanonicalType.Binary when value is byte[] bytes:
                if (bytes.Length > column.MaxLength) throw new InvalidOperationException("transform_value_too_long");
                return;
            case CanonicalType.DateTime:
                _ = Timestamp(value, column.Scale ?? 6);
                return;
            case CanonicalType.Date:
                _ = Day(value, true);
                return;
            case CanonicalType.Boolean when value is bool:
            case CanonicalType.Int32 when value is int or bool:
            case CanonicalType.Int64 when value is long or int:
            case CanonicalType.Double when value is double d && double.IsFinite(d):
            case CanonicalType.Double when value is float f && float.IsFinite(f):
                return;
        }
        _ = Text(value, column);
    }

    public static string Text(object value, ColumnSchema column) => column.CanonicalType switch
    {
        CanonicalType.String when value is string s => s,
        CanonicalType.Boolean when value is bool b => b ? "1" : "0",
        CanonicalType.Boolean when IsInteger(value) && Integer(value) is 0 or 1 => Integer(value).ToString(s_invariant),
        CanonicalType.Int32 when value is bool b => b ? "1" : "0", // MySQL TINYINT(1)
        CanonicalType.Int32 when IsInteger(value) => checked((int)Integer(value)).ToString(s_invariant),
        CanonicalType.Int64 when IsInteger(value) => Integer(value).ToString(s_invariant),
        CanonicalType.Decimal when value is string || IsInteger(value) =>
            FixedPoint(Convert.ToString(value, s_invariant)!, column.Precision!.Value, column.Scale!.Value),
        CanonicalType.Double when value is double d && double.IsFinite(d) => d.ToString("R", s_invariant),
        CanonicalType.Double when value is float f && float.IsFinite(f) => f.ToString("R", s_invariant),
        CanonicalType.Date => Day(value, dateOnly: true).ToString("yyyy-MM-dd", s_invariant),
        CanonicalType.DateTime => Timestamp(value, column.Scale ?? 6).ToString("yyyy-MM-dd HH:mm:ss.ffffff", s_invariant),
        CanonicalType.Binary when value is byte[] bytes => Convert.ToBase64String(bytes),
        _ => throw new InvalidOperationException("transform_value_type_mismatch")
    };

    public static object Parse(string text, ColumnSchema column)
    {
        var type = column.CanonicalType;
        // The BCL numeric parsers accept trailing NULs. They must not silently
        // collapse distinct source values into the same predicate operand.
        if (type != CanonicalType.String && text.Contains('\0'))
            throw new InvalidOperationException("transform_conversion_failed");
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        object result = type switch
        {
            CanonicalType.String => text,
            CanonicalType.Boolean when text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
            CanonicalType.Boolean when text == "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
            CanonicalType.Int32 when int.TryParse(text, integer, s_invariant, out var i) => i,
            CanonicalType.Int64 when long.TryParse(text, integer, s_invariant, out var l) => l,
            CanonicalType.Decimal => FixedPoint(text, column.Precision!.Value, column.Scale!.Value),
            CanonicalType.Double => ParseDouble(text),
            CanonicalType.Date when DateOnly.TryParseExact(text, "yyyy-MM-dd", s_invariant, DateTimeStyles.None, out var date) => date,
            CanonicalType.DateTime when DateTime.TryParseExact(text, s_dateTimes, s_invariant, DateTimeStyles.None, out var dt) => dt,
            CanonicalType.Binary => Convert.FromBase64String(text),
            _ => throw new InvalidOperationException("transform_conversion_failed")
        };
        Validate(result, column);
        return result;
    }

    private static double ParseDouble(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, s_invariant, out var value) || !double.IsFinite(value))
            throw new InvalidOperationException("transform_conversion_failed");

        // Compare significant decimal digits, not culture-specific spellings.
        // Exponents, insignificant zeros and the two zero signs are equivalent.
        // System.Decimal would itself round long input before this comparison.
        var expected = SignificantDigits(text);
        // Beyond 2^53 the shortest round-trip spelling of an integer can be
        // identical to the input even though the binary value is a nearby integer.
        var format = expected.Exponent >= 0 ? "F0" : "R";
        if (expected != SignificantDigits(value.ToString(format, s_invariant)))
            throw new InvalidOperationException("transform_precision_lost");
        return value;
    }

    private static (bool Negative, string Digits, long Exponent) SignificantDigits(string text)
    {
        var input = text.AsSpan().Trim();
        var negative = input.StartsWith("-");
        if (negative || input.StartsWith("+")) input = input[1..];
        var e = input.IndexOfAny('e', 'E');
        var exponent = 0;
        if (e >= 0)
        {
            if (!int.TryParse(input[(e + 1)..], NumberStyles.AllowLeadingSign, s_invariant, out exponent))
                throw new InvalidOperationException("transform_conversion_failed");
            input = input[..e];
        }
        var dot = input.IndexOf('.');
        var fraction = dot < 0 ? 0 : input.Length - dot - 1;
        var digits = (dot < 0 ? input.ToString() : string.Concat(input[..dot], input[(dot + 1)..]))
            .AsSpan().TrimStart('0');
        if (digits.IsEmpty) return (false, "", 0);
        var significant = digits.TrimEnd('0');
        return (negative, significant.ToString(), (long)exponent - fraction + digits.Length - significant.Length);
    }

    public static DateOnly Day(object value, bool dateOnly = false)
    {
        if (value is DateOnly date) return date;
        var time = Timestamp(value, 6);
        if (dateOnly && time.TimeOfDay != TimeSpan.Zero) throw new InvalidOperationException("transform_date_not_midnight");
        return DateOnly.FromDateTime(time);
    }

    private static DateTime Timestamp(object value, int scale)
    {
        var time = value switch
        {
            DateTime dt => dt,
            DateTimeOffset offset => offset.UtcDateTime,
            _ => throw new InvalidOperationException("transform_value_type_mismatch")
        };
        // The target encoder stores source wall time, or UTC for explicitly offset instants.
        if (time.Ticks % (scale == 6 ? 10 : (long)Math.Pow(10, 7 - scale)) != 0)
            throw new InvalidOperationException("timestamp_precision_exceeded");
        return time;
    }

    private static bool IsInteger(object value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or decimal;

    private static long Integer(object value) => value is decimal d && decimal.Truncate(d) != d
        ? throw new InvalidOperationException("transform_conversion_failed")
        : Convert.ToInt64(value, s_invariant);

    // Source adapters deliberately deliver DECIMAL(38, s) as text. Never pass it through
    // System.Decimal or Double, both of which could silently round a representable value.
    private static string FixedPoint(string text, int precision, int scale)
    {
        var input = text.AsSpan();
        var negative = input.StartsWith("-");
        if (negative || input.StartsWith("+")) input = input[1..];
        var dot = input.IndexOf('.');
        var whole = dot < 0 ? input : input[..dot];
        var fraction = dot < 0 ? default : input[(dot + 1)..];
        if ((whole.IsEmpty && fraction.IsEmpty) || whole.ContainsAnyExceptInRange('0', '9') ||
            fraction.ContainsAnyExceptInRange('0', '9'))
            throw new InvalidOperationException("transform_decimal_invalid");
        whole = whole.TrimStart('0');
        fraction = fraction.TrimEnd('0');
        if (whole.Length > precision - scale || fraction.Length > scale)
            throw new InvalidOperationException("transform_decimal_overflow");
        var sign = negative && (!whole.IsEmpty || !fraction.IsEmpty) ? "-" : "";
        return sign + (whole.IsEmpty ? "0" : whole.ToString()) +
               (scale == 0 ? "" : "." + fraction.ToString().PadRight(scale, '0'));
    }
}
