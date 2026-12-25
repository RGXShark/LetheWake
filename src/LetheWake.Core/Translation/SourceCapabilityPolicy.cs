using System.Globalization;
using System.Text.RegularExpressions;
using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>Outcome of the source-side MLOG purge safety gate. Allowed only when every fact is proven.</summary>
public sealed record SourcePurgeVerdict
{
    public bool Allowed { get; init; }
    public IReadOnlyList<string> Blockers { get; init; } = [];

    public string ReasonCode => Allowed ? "allowed" : Blockers.Count > 0 ? Blockers[0] : "blocked";
}

/// <summary>
/// Pure, fail-closed source-side safety policies. These functions only consume observed source
/// facts; they never decide a watermark, a target type or a recovery action.
/// </summary>
public static class SourceCapabilityPolicy
{
    /// <summary>
    /// Decides whether the source-side destructive DELETE against an Oracle MLOG may be attempted.
    /// Cleanup is forbidden when the log is shared, has no proven SEQUENCE$$ switch, the role is
    /// unknown or the source is a read-only standby. Any unknown fact blocks the purge.
    /// </summary>
    public static SourcePurgeVerdict EvaluateOracleMlogPurge(OracleSourceCapability capability, bool dedicatedOracleMlog)
    {
        ArgumentNullException.ThrowIfNull(capability);
        var blockers = new List<string>();

        if (!dedicatedOracleMlog)
        {
            blockers.Add("mlog_shared_log");
        }

        var mlog = capability.Mlog;
        if (!mlog.MetadataFound)
        {
            blockers.Add("mlog_metadata_unknown");
        }

        if (mlog.SequenceEnabled != true)
        {
            blockers.Add("mlog_sequence_disabled");
        }

        if (!mlog.HasSequenceColumn)
        {
            blockers.Add("mlog_sequence_column_missing");
        }

        if (!capability.Role.IsVerified)
        {
            blockers.Add("source_role_unknown");
        }

        if (capability.Role.IsReadOnly)
        {
            blockers.Add("source_read_only");
        }

        if (capability.Role.IsPhysicalStandby)
        {
            blockers.Add("source_not_primary");
        }

        return new SourcePurgeVerdict { Allowed = blockers.Count == 0, Blockers = blockers };
    }

    /// <summary>True when the source-side MLOG facts prove the ordered incremental mode is usable.</summary>
    public static bool IsOracleOrderedMlogUsable(OracleSourceCapability capability) =>
        capability.Mlog.IsOrderedCdcUsable && capability.Role.IsVerified;
}

/// <summary>Parses the raw data-dictionary text of Oracle role / open mode / Data Guard lag.</summary>
public static partial class OracleCapabilityText
{
    public static SourceDatabaseRole ParseDatabaseRole(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "PRIMARY" => SourceDatabaseRole.Primary,
            "PHYSICAL STANDBY" => SourceDatabaseRole.PhysicalStandby,
            _ => SourceDatabaseRole.Unknown
        };

    public static SourceOpenMode ParseOpenMode(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "READ WRITE" => SourceOpenMode.ReadWrite,
            "READ ONLY" => SourceOpenMode.ReadOnly,
            "READ ONLY WITH APPLY" => SourceOpenMode.ReadOnlyWithApply,
            "MOUNTED" => SourceOpenMode.Mounted,
            _ => SourceOpenMode.Unknown
        };

    /// <summary>
    /// Parses a V$DATAGUARD_STATS VALUE interval (for example <c>+00 00:05:00</c>).
    /// An unparseable or negative value returns null (unknown), never zero.
    /// </summary>
    public static TimeSpan? ParseApplyLag(object? value)
    {
        if (value is null || value is DBNull)
        {
            return null;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrEmpty(text) || text.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = IntervalPattern().Match(text);
        if (!match.Success)
        {
            return null;
        }

        if (match.Groups["sign"].Value == "-")
        {
            return null;
        }

        var days = long.Parse(match.Groups["days"].Success ? match.Groups["days"].Value : "0", CultureInfo.InvariantCulture);
        var hours = int.Parse(match.Groups["hours"].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture);
        var seconds = int.Parse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture);
        var fraction = match.Groups["fraction"].Success
            ? TimeSpan.FromTicks(long.Parse(match.Groups["fraction"].Value.PadRight(7, '0')[..7], CultureInfo.InvariantCulture))
            : TimeSpan.Zero;

        if (days > int.MaxValue || hours > 23 || minutes > 59 || seconds > 59)
        {
            return null;
        }

        return new TimeSpan((int)days, hours, minutes, seconds) + fraction;
    }

    [GeneratedRegex(@"^(?<sign>[+-])?\s*(?:(?<days>\d+)\s+)?(?<hours>\d{1,2}):(?<minutes>\d{2}):(?<seconds>\d{2})(?:\.(?<fraction>\d{1,9}))?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex IntervalPattern();
}

/// <summary>
/// A persisted MLOG sequence gap fact. Sequences strictly between <see cref="FromExclusive"/> and
/// <see cref="ToExclusive"/> were missing from the visible log when last observed. A gap is only
/// crossed when <see cref="ConfirmedAtUtc"/> is set by an explicit operator / C2 decision.
/// </summary>
public sealed record OracleMlogGapFact
{
    public long FromExclusive { get; init; }
    public long ToExclusive { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public int SeenCount { get; init; }
    public DateTimeOffset? ConfirmedAtUtc { get; init; }
    public bool IsConfirmed => ConfirmedAtUtc.HasValue;
}

/// <summary>
/// Facts-only outcome of a sequence scan. <see cref="SafeAdvanceExclusive"/> is the highest sequence
/// for which every sequence in (CheckpointExclusive, SafeAdvanceExclusive] is observed or covered by
/// a previously confirmed gap. It is NEVER max(observed) when an unresolved gap exists.
/// </summary>
public sealed record OracleMlogSequenceVerdict
{
    public long CheckpointExclusive { get; init; }
    public long SafeAdvanceExclusive { get; init; }
    public long HighestObserved { get; init; }
    public bool BlockedByGap { get; init; }
    public string ReasonCode { get; init; } = string.Empty;
    public OracleMlogGapFact? PendingGap { get; init; }
    public IReadOnlyList<OracleMlogGapFact> Gaps { get; init; } = [];
}

/// <summary>
/// Sequence facts for Oracle SEQUENCE$$ MLOG reads: supports non-zero starts, long transactions
/// and rollback holes without ever jumping to max(sequence). The persisted gap records round-trip
/// through plain JSON so the recovery state store can keep them.
/// </summary>
public static class OracleMlogSequenceRules
{
    /// <summary>
    /// Exclusive start checkpoint for a sequence-ordered MLOG whose lowest visible sequence is
    /// <paramref name="lowestVisibleSequence"/>. Never silently hard-code 0 (non-zero start).
    /// </summary>
    public static long StartExclusive(long lowestVisibleSequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lowestVisibleSequence);
        return lowestVisibleSequence <= 1 ? 0 : lowestVisibleSequence - 1;
    }

    /// <summary>
    /// Marks a gap as confirmed (crossable). This is an explicit decision fact; the evaluator never
    /// sets it on its own.
    /// </summary>
    public static OracleMlogGapFact ConfirmGap(OracleMlogGapFact gap, DateTimeOffset confirmedAtUtc) =>
        gap with { ConfirmedAtUtc = confirmedAtUtc };

    /// <summary>
    /// Evaluates the visible sequence facts against the checkpoint and previously persisted gaps.
    /// Advances only across the contiguous observed prefix (or a gap that was explicitly confirmed);
    /// the first unresolved hole blocks the safe advance and becomes <see cref="OracleMlogSequenceVerdict.PendingGap"/>.
    /// </summary>
    public static OracleMlogSequenceVerdict Evaluate(
        long checkpointExclusive,
        IReadOnlyList<long> observedSequences,
        IReadOnlyList<OracleMlogGapFact>? knownGaps,
        DateTimeOffset observedAtUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(checkpointExclusive);
        ArgumentNullException.ThrowIfNull(observedSequences);

        var prior = knownGaps ?? [];
        var observed = observedSequences
            .Where(sequence => sequence > checkpointExclusive)
            .Distinct()
            .OrderBy(sequence => sequence)
            .ToArray();
        var highest = observed.Length == 0 ? checkpointExclusive : observed[^1];

        var cursor = checkpointExclusive;
        OracleMlogGapFact? pending = null;
        var index = 0;
        while (index < observed.Length)
        {
            var next = observed[index];
            if (next <= cursor)
            {
                index++;
                continue;
            }

            if (next == cursor + 1)
            {
                cursor = next;
                index++;
                continue;
            }

            if (IsCoveredByConfirmedGap(prior, cursor, next))
            {
                cursor = next;
                index++;
                continue;
            }

            pending = new OracleMlogGapFact { FromExclusive = cursor, ToExclusive = next };
            break;
        }

        if (pending is not null)
        {
            var matched = prior.FirstOrDefault(gap => !gap.IsConfirmed &&
                gap.FromExclusive == pending.FromExclusive && gap.ToExclusive == pending.ToExclusive);
            var gap = matched is null
                ? pending with { FirstSeenUtc = observedAtUtc, LastSeenUtc = observedAtUtc, SeenCount = 1 }
                : matched with { LastSeenUtc = observedAtUtc, SeenCount = matched.SeenCount + 1 };

            var gaps = new List<OracleMlogGapFact> { gap };
            gaps.AddRange(prior.Where(gap2 => !gap2.IsConfirmed &&
                gap2.FromExclusive >= pending.ToExclusive && !HasSeen(gap2, observed)));
            return new OracleMlogSequenceVerdict
            {
                CheckpointExclusive = checkpointExclusive,
                SafeAdvanceExclusive = cursor,
                HighestObserved = highest,
                BlockedByGap = true,
                ReasonCode = "mlog_sequence_gap_pending",
                PendingGap = gap,
                Gaps = gaps
            };
        }

        var remaining = prior
            .Where(gap => !gap.IsConfirmed && gap.FromExclusive >= cursor && !HasSeen(gap, observed))
            .ToList();
        return new OracleMlogSequenceVerdict
        {
            CheckpointExclusive = checkpointExclusive,
            SafeAdvanceExclusive = cursor,
            HighestObserved = highest,
            BlockedByGap = false,
            ReasonCode = observed.Length == 0 ? "mlog_no_visible_change" : "mlog_sequence_contiguous",
            Gaps = remaining
        };
    }

    private static bool IsCoveredByConfirmedGap(IReadOnlyList<OracleMlogGapFact> gaps, long cursor, long next) =>
        gaps.Any(gap => gap.IsConfirmed && gap.FromExclusive <= cursor && gap.ToExclusive >= next);

    private static bool HasSeen(OracleMlogGapFact gap, IReadOnlyList<long> observed) =>
        observed.Any(sequence => sequence > gap.FromExclusive && sequence < gap.ToExclusive);
}