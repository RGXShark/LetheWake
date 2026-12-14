using System.Globalization;

namespace LetheWake.Core.Translation;

/// <summary>
/// Numeric checksums still use System.Decimal. Parsing can round a long fraction
/// silently, so only accept fixed-point input that round-trips exactly.
/// </summary>
public static class ExactDecimal
{
    public static decimal Parse(string text)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(text, style, CultureInfo.InvariantCulture, out var result) ||
            Normalize(text) != Normalize(result.ToString(CultureInfo.InvariantCulture)))
        {
            throw new InvalidOperationException("checksum_precision_exceeded");
        }

        return result;
    }

    private static string Normalize(string value)
    {
        var unsigned = value.TrimStart('+', '-');
        var parts = unsigned.Split('.');
        var integral = parts[0].TrimStart('0');
        var fraction = parts.Length == 2 ? parts[1].TrimEnd('0') : "";
        var sign = value.StartsWith('-') && (integral.Length > 0 || fraction.Length > 0) ? "-" : "";
        return sign + integral + "." + fraction;
    }
}
