using System.Globalization;
using Oracle.ManagedDataAccess.Types;

namespace LetheWake.Sources.Oracle;

/// <summary>
/// Exact numeric normalization for Oracle source values. An Oracle NUMBER may have up to 38
/// digits; it must never be routed through double/float. When the value fits a System.Decimal
/// exactly it is returned as decimal; otherwise its exact OracleDecimal text is preserved.
/// </summary>
public static class OracleNumericValues
{
    public static object Normalize(OracleDecimal value)
    {
        try
        {
            var candidate = value.Value;
            if (value == new OracleDecimal(candidate))
            {
                return candidate;
            }
        }
        catch (OverflowException)
        {
            // expected for 29..38 digit values
        }

        return ToExactText(value);
    }

    /// <summary>OracleDecimal.ToString() formats with a period independent of the current culture.</summary>
    public static string ToExactText(OracleDecimal value) => value.ToString();

    public static string ToInvariantText(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}