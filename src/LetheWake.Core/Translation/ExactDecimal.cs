using System.Globalization;
using System.Text;

namespace LetheWake.Core.Translation;

/// <summary>
/// Numeric checksums still use System.Decimal. Parsing can round a long fraction
/// silently, so only accept numeric text that round-trips exactly.
///
/// W1-F also defines the culture-invariant canonical decimal text used by the
/// encoder/projection/fingerprint comparisons: optional sign, digits, at most one
/// decimal point and an optional base-10 exponent, normalized to a plain fixed-point
/// string with no leading zeros and no trailing fraction zeros ("0" for zero).
/// </summary>
public static class ExactDecimal
{
    private const NumberStyles ParseStyle =
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

    private const int MaxExpandedExponent = 10_000;

    public static decimal Parse(string text)
    {
        if (!TryParse(text, out var result))
        {
            throw new InvalidOperationException("checksum_precision_exceeded");
        }

        return result;
    }

    /// <summary>
    /// Parses decimal text (including scientific notation) only when the exact input value is
    /// representable by <see cref="decimal"/>; any rounding/overflow returns false.
    /// </summary>
    public static bool TryParse(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (!decimal.TryParse(trimmed, ParseStyle, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        if (!TryReadShape(trimmed, out var input) ||
            !TryReadShape(parsed.ToString(CultureInfo.InvariantCulture), out var roundTrip) ||
            input != roundTrip)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>
    /// Canonical culture-invariant decimal text: no exponent, no leading zeros, no trailing
    /// fraction zeros. "-0" normalizes to "0"; "1.2300" and "1.23E+0" both normalize to "1.23".
    /// </summary>
    public static string Normalize(string text)
    {
        if (!TryNormalize(text, out var normalized))
        {
            throw new FormatException("decimal_text_invalid");
        }

        return normalized;
    }

    public static bool TryNormalize(string? text, out string normalized)
    {
        normalized = string.Empty;
        if (!TryReadShape(text, out var shape))
        {
            return false;
        }

        normalized = FormatShape(shape);
        return true;
    }

    /// <summary>True when both spellings denote the same exact decimal value.</summary>
    public static bool AreEquivalent(string left, string right) =>
        TryNormalize(left, out var a) && TryNormalize(right, out var b) &&
        string.Equals(a, b, StringComparison.Ordinal);

    /// <summary>
    /// Writes the exact value with exactly <paramref name="scale"/> fraction digits
    /// (padded with zeros). Refuses when the value has more significant fraction digits
    /// than the target scale instead of rounding.
    /// </summary>
    public static string FormatScaled(string text, int scale)
    {
        if (scale is < 0 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        if (!TryReadShape(text, out var shape))
        {
            throw new FormatException("decimal_text_invalid");
        }

        if (shape.Digits.Length > 0 && -shape.Exponent > scale)
        {
            throw new InvalidOperationException("decimal_scale_exceeded");
        }

        return FormatShape(shape, scale);
    }

    /// <summary>
    /// True when the value fits exactly in a DECIMAL(precision, scale) column: the integer
    /// digits must not exceed precision - scale and the value must not require more than
    /// scale fraction digits (trailing zeros are insignificant).
    /// </summary>
    public static bool Fits(string text, int precision, int scale)
    {
        if (precision is < 1 or > 38 || scale < 0 || scale > precision)
        {
            return false;
        }

        if (!TryReadShape(text, out var shape))
        {
            return false;
        }

        if (shape.Digits.Length == 0)
        {
            return true;
        }

        var fractionDigits = Math.Max(0, -shape.Exponent);
        if (fractionDigits > scale)
        {
            return false;
        }

        var integerDigits = Math.Max(0, shape.Digits.Length + shape.Exponent);
        return integerDigits <= precision - scale;
    }

    public static bool Fits(decimal value, int precision, int scale) =>
        Fits(value.ToString(CultureInfo.InvariantCulture), precision, scale);

    private static string FormatShape(Shape shape) => FormatShape(shape, null);

    private static string FormatShape(Shape shape, int? forcedScale)
    {
        if (shape.Digits.Length == 0)
        {
            return forcedScale is > 0 ? "0." + new string('0', forcedScale.Value) : "0";
        }

        var scale = forcedScale ?? Math.Max(0, -shape.Exponent);
        var integerPart = shape.Digits.Length + shape.Exponent;
        var sb = new StringBuilder(shape.Digits.Length + Math.Max(0, scale) + 4);
        if (shape.Negative)
        {
            sb.Append('-');
        }

        if (integerPart > 0)
        {
            if (integerPart >= shape.Digits.Length)
            {
                sb.Append(shape.Digits);
                sb.Append('0', integerPart - shape.Digits.Length);
            }
            else
            {
                sb.Append(shape.Digits, 0, integerPart);
            }
        }
        else
        {
            sb.Append('0');
        }

        if (scale > 0)
        {
            sb.Append('.');
            if (integerPart < 0)
            {
                sb.Append('0', -integerPart);
                sb.Append(shape.Digits);
            }
            else if (integerPart < shape.Digits.Length)
            {
                sb.Append(shape.Digits, integerPart, shape.Digits.Length - integerPart);
            }

            var produced = shape.Digits.Length - Math.Clamp(integerPart, 0, shape.Digits.Length);
            if (integerPart < 0)
            {
                produced = -integerPart + shape.Digits.Length;
            }

            if (produced < scale)
            {
                sb.Append('0', scale - produced);
            }
        }

        return sb.ToString();
    }

    private static bool TryReadShape(string? text, out Shape shape)
    {
        shape = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        var index = 0;
        var negative = false;
        if (span[index] is '+' or '-')
        {
            negative = span[index] == '-';
            index++;
        }

        if (index >= span.Length)
        {
            return false;
        }

        var exponent = 0;
        var exponentIndex = span[index..].IndexOfAny('e', 'E');
        var mantissaEnd = exponentIndex < 0 ? span.Length : index + exponentIndex;
        if (exponentIndex >= 0)
        {
            if (!int.TryParse(span[(mantissaEnd + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                    out exponent))
            {
                return false;
            }
        }

        var digits = new StringBuilder(mantissaEnd - index);
        var fractionDigits = 0;
        var seenDot = false;
        var digitCount = 0;
        for (var i = index; i < mantissaEnd; i++)
        {
            var c = span[i];
            if (c == '.')
            {
                if (seenDot)
                {
                    return false;
                }

                seenDot = true;
                continue;
            }

            if (c is < '0' or > '9')
            {
                return false;
            }

            digits.Append(c);
            digitCount++;
            if (seenDot)
            {
                fractionDigits++;
            }
        }

        if (digitCount == 0)
        {
            return false;
        }

        var digitSpan = digits.ToString().AsSpan();
        var start = 0;
        while (start < digitSpan.Length && digitSpan[start] == '0')
        {
            start++;
        }

        if (start == digitSpan.Length)
        {
            shape = new Shape(false, string.Empty, 0);
            return true;
        }

        var end = digitSpan.Length;
        while (end > start && digitSpan[end - 1] == '0')
        {
            end--;
        }

        var significant = digitSpan[start..end].ToString();
        var normalizedExponent = (long)exponent - fractionDigits + (digitSpan.Length - end);
        if (normalizedExponent > MaxExpandedExponent || normalizedExponent < -MaxExpandedExponent)
        {
            return false;
        }

        shape = new Shape(negative, significant, (int)normalizedExponent);
        return true;
    }

    private readonly record struct Shape(bool Negative, string Digits, int Exponent);
}