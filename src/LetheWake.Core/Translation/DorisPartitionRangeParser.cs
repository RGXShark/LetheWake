using System.Globalization;
using System.Text.RegularExpressions;

namespace LetheWake.Core.Translation;

/// <summary>
/// Parses Apache Doris SHOW PARTITIONS Range strings and matches strictly against the LOWER bound
/// so adjacent days (e.g. [2026-11-30, 2026-12-01) vs [2026-12-01, 2026-12-02)) are never confused.
/// </summary>
public static partial class DorisPartitionRangeParser
{
    public static bool MatchesLowerBoundDay(string? rangeText, DateOnly targetDay)
    {
        if (string.IsNullOrWhiteSpace(rangeText))
        {
            return false;
        }

        var splitIdx = rangeText.IndexOf("..", StringComparison.Ordinal);
        var lowerSegment = splitIdx >= 0 ? rangeText[..splitIdx] : rangeText;

        var match = DatePattern().Match(lowerSegment);
        if (!match.Success)
        {
            return false;
        }

        return DateOnly.TryParseExact(
            match.Value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var lowerDay) && lowerDay == targetDay;
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();
}
