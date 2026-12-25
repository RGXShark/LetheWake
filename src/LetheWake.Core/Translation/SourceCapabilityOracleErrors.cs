using System.Text.RegularExpressions;

namespace LetheWake.Core.Translation;

/// <summary>
/// Structured classification of Oracle errors that matter to source capability probes and MLOG
/// reads. In particular ORA-00904 is classified by the specific quoted identifier it names: a
/// missing SEQUENCE$$ column is different from a missing primary-key / projection column.
/// </summary>
public static partial class OracleErrorClassifier
{
    public const string SequenceColumnName = "SEQUENCE$$";

    /// <summary>Extracts the numeric ORA error (for example ORA-00904 -> 904).</summary>
    public static int? ExtractErrorNumber(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        var match = ErrorNumberPattern().Match(message);
        return match.Success ? int.Parse(match.Groups["number"].Value) : null;
    }

    /// <summary>
    /// Extracts the quoted identifier from an ORA-00904 message. Oracle prints
    /// <c>ORA-00904: "MLOG$_UNIT"."UNIT_RRN": invalid identifier</c>; the last quoted token is the
    /// column. Returns null when there is no quoted identifier (never assume SEQUENCE$$).
    /// </summary>
    public static string? MissingIdentifier(string? message)
    {
        if (string.IsNullOrEmpty(message) || !message.Contains("ORA-00904", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tokens = QuotedTokenPattern().Matches(message);
        return tokens.Count == 0 ? null : tokens[^1].Groups["identifier"].Value;
    }

    /// <summary>
    /// Classifies an ORA-00904 raised by an Oracle MLOG statement. Only an identifier naming
    /// SEQUENCE$$ reports <c>mlog_sequence_column_missing</c>; any other named column reports
    /// <c>mlog_required_column_missing:&lt;NAME&gt;</c>, and an unparseable message reports
    /// <c>mlog_invalid_identifier</c>. Never blanket-map every ORA-00904 to the sequence column.
    /// </summary>
    public static string ClassifyMlogInvalidIdentifier(string? message)
    {
        var identifier = MissingIdentifier(message);
        if (identifier is null)
        {
            return "mlog_invalid_identifier";
        }

        return identifier.Equals(SequenceColumnName, StringComparison.OrdinalIgnoreCase)
            ? "mlog_sequence_column_missing"
            : $"mlog_required_column_missing:{identifier}";
    }

    /// <summary>True for Oracle errors that mean the answer is not visible to this account (Unknown, not safe).</summary>
    public static bool IsPermissionOrVisibilityDenied(int? errorNumber) =>
        errorNumber is 942 or 1031 or 1039;

    [GeneratedRegex(@"ORA-(?<number>\d{5})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ErrorNumberPattern();

    [GeneratedRegex("\"(?<identifier>[^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedTokenPattern();
}