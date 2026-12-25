using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Maps 06-E detailed source facts to the frozen 01-I contract DTOs consumed by 05-C2
/// (<see cref="SourceCapabilityFacts"/>, <see cref="SourceTimeBoundaryFacts"/>,
/// <see cref="SourceMlogSequenceFacts"/>, <see cref="SourceSequenceGap"/>).
/// Only source facts are emitted; watermark and recovery decisions stay with 05-C2.
/// </summary>
public static class SourceCapabilityMapping
{
    /// <summary>
    /// Probe Unknowns marker: the visible SEQUENCE$$ range was observed (possibly contiguous), but
    /// the lower, not-yet-visible prefix is unproven. A lower sequence can still be in an open
    /// transaction and commit after a full scan, so MIN/MAX/COUNT never prove a safe start.
    /// </summary>
    public const string VisibleRangeLowerPrefixUnproven = "mlog_visible_sequence_range_lower_prefix_unproven";

    public static SourceTimeBoundaryFacts ToTimeBoundaryFacts(
        SourceRoleFacts role,
        DateTime? sourceClock,
        bool futureTimestampObserved = false,
        bool permissionDenied = false)
    {
        ArgumentNullException.ThrowIfNull(role);
        var boundary = sourceClock is { } clock
            ? SourceReadWindow.ResolveUpperBound(role, clock)
            : SourceTimeBoundary.Unknown("source_clock_unavailable");

        return new SourceTimeBoundaryFacts
        {
            DatabaseRole = role.Role,
            IsReadOnly = role.OpenMode == SourceOpenMode.Unknown ? null : role.IsReadOnly,
            ReplicationLagSeconds = role.ApplyLag?.TotalSeconds,
            VisibilityLagSeconds = VisibilityLag(role),
            SafeVisibleCommitBoundaryUtc = boundary.SafeUpperExclusive is { } upper ? new DateTimeOffset(upper) : null,
            FutureTimestampObserved = futureTimestampObserved,
            PermissionDenied = permissionDenied || role.PermissionDenied,
            BlockerCode = boundary.IsVerified ? null : ToBlockerCode(boundary.ReasonCode),
            FormatVersion = 1
        };
    }

    public static SourceMlogSequenceFacts ToMlogSequenceFacts(
        OracleSourceCapability capability,
        TableSyncConfig table,
        IReadOnlyList<OracleMlogGapFact>? persistedGaps = null)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(table);
        var verdict = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, table.DedicatedOracleMlog);

        var gaps = new List<SourceSequenceGap>();
        foreach (var gap in persistedGaps ?? [])
        {
            if (gap.IsConfirmed)
            {
                continue;
            }

            var inclusive = ToSourceSequenceGap(gap);
            if (inclusive is not null)
            {
                gaps.Add(inclusive);
            }
        }

        var mlog = capability.Mlog;

        // The range observation is only needed for a dedicated MLOG that actually has
        // SEQUENCE$$. Every other capability failure is raised separately by the adjudicator.
        var rangeObservationRequired = mlog.HasSequenceColumn && table.DedicatedOracleMlog;
        var observedRangeUnavailable = rangeObservationRequired && IsRangeObservationUnavailable(capability, mlog);

        // A visible MIN/MAX/COUNT range is only an observation. count == MAX - MIN + 1 proves
        // the CURRENTLY VISIBLE rows are contiguous; it cannot prove that no lower sequence is
        // absent: a lower sequence can still sit in an open transaction and commit after the
        // full scan (late-commit prefix). So no safe start is derived from this evidence:
        // SafeNonZeroStartSequence stays null until an independent lower-bound proof exists.
        // Never guess MIN-1, MAX(SEQUENCE$$) or a hard-coded zero. A non-contiguous visible
        // range is the stronger (proof) blocker mlog_unclosed_sequence_gaps. An empty log
        // (count 0) or missing bounds also stay null: the caller must supply an explicit
        // InitialSequence / trusted checkpoint or accept incremental-unready.
        string? proofBlocker = null;
        if (!observedRangeUnavailable && mlog.IsOrderedCdcUsable && table.DedicatedOracleMlog &&
            mlog.MinimumSequence is not null && mlog.MaximumSequence is not null &&
            mlog.RowCount is { } count && count > 0 &&
            count != mlog.MaximumSequence.Value - mlog.MinimumSequence.Value + 1)
        {
            proofBlocker = "mlog_unclosed_sequence_gaps";
        }

        var blocker = verdict.Allowed ? null : verdict.ReasonCode;
        if (proofBlocker is not null &&
            (blocker is null || blocker is "source_read_only" or "source_not_primary"))
        {
            // Cleanup-only blockers never authorise the ordered read, so let the proof blocker
            // surface instead (it does block the read boundary decision).
            blocker = proofBlocker;
        }

        return new SourceMlogSequenceFacts
        {
            HasSequenceColumn = mlog.HasSequenceColumn,
            DedicatedMlog = table.DedicatedOracleMlog,
            // Never derived from a visible MIN/MAX/COUNT range (see comment above): only an
            // independent lower-bound proof may fill this field.
            SafeNonZeroStartSequence = null,
            // Observed bounds are retained as observations only. MinObservedSequence is the
            // lowest visible SEQUENCE$$ and is NOT a safe start (MIN-1 is never derived).
            MinObservedSequence = mlog.MinimumSequence,
            MaxObservedSequence = mlog.MaximumSequence,
            ObservedRowCount = mlog.RowCount,
            ObservedRangeUnavailable = observedRangeUnavailable,
            UnclosedSequenceGaps = gaps,
            SourceLogCleanupAllowed = verdict.Allowed,
            BlockerCode = blocker,
            FormatVersion = 1
        };
    }

    /// <summary>
    /// True when the required visible MLOG range could not be observed as a valid snapshot:
    /// permission was denied, the bounds query failed or returned an unexpected shape (row count
    /// null), a non-empty range lacks its MIN/MAX bounds, the bounds are inconsistent
    /// (MIN &gt; MAX), or a reported zero count still carries non-null bounds. An empty log with
    /// COUNT = 0 and both bounds null is a valid observable empty state (unavailable = false).
    /// </summary>
    private static bool IsRangeObservationUnavailable(OracleSourceCapability capability, OracleMlogFacts mlog)
    {
        if (capability.PermissionDenied)
        {
            return true;
        }

        if (mlog.RowCount is not { } count || count < 0)
        {
            return true;
        }

        if (count == 0)
        {
            return mlog.MinimumSequence is not null || mlog.MaximumSequence is not null;
        }

        if (mlog.MinimumSequence is not { } minimum || mlog.MaximumSequence is not { } maximum)
        {
            return true;
        }

        return minimum > maximum;
    }

    public static SourceCapabilityFacts ToCapabilityFacts(
        OracleSourceCapability capability,
        TableSyncConfig table,
        DateTime? sourceClock,
        IReadOnlyList<OracleMlogGapFact>? persistedGaps = null,
        bool futureTimestampObserved = false)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(table);
        var time = ToTimeBoundaryFacts(capability.Role, sourceClock, futureTimestampObserved, capability.PermissionDenied);
        var mlog = ToMlogSequenceFacts(capability, table, persistedGaps);

        string? blocker = time.BlockerCode;
        if (blocker is null && table.IncrementalStrategy == IncrementalStrategy.OracleMlog)
        {
            blocker = mlog.BlockerCode;
        }

        if (blocker is null && capability.PermissionDenied)
        {
            blocker = "permission_denied";
        }

        return new SourceCapabilityFacts
        {
            TimeBoundary = time,
            Mlog = mlog,
            BlockerCode = blocker,
            FormatVersion = 1
        };
    }

    /// <summary>Converts the exclusive 06-E gap fact into the contract inclusive gap range.</summary>
    public static SourceSequenceGap? ToSourceSequenceGap(OracleMlogGapFact gap)
    {
        ArgumentNullException.ThrowIfNull(gap);
        var from = gap.FromExclusive + 1;
        var to = gap.ToExclusive - 1;
        return from > to ? null : new SourceSequenceGap(from, to);
    }

    /// <summary>Converts the contract inclusive gap back into the 06-E exclusive gap fact.</summary>
    public static OracleMlogGapFact FromSourceSequenceGap(SourceSequenceGap gap) =>
        new()
        {
            FromExclusive = gap.FromInclusive - 1,
            ToExclusive = gap.ToInclusive + 1,
            SeenCount = 1
        };

    public static IReadOnlyList<SourceSequenceGap> ToSourceSequenceGaps(IEnumerable<OracleMlogGapFact> gaps)
    {
        var result = new List<SourceSequenceGap>();
        foreach (var gap in gaps)
        {
            if (gap.IsConfirmed)
            {
                continue;
            }

            if (ToSourceSequenceGap(gap) is { } inclusive)
            {
                result.Add(inclusive);
            }
        }

        return result;
    }

    public static string ToBlockerCode(string? reason) => reason switch
    {
        null or "" => "source_capability_unobserved",
        "dg_lag_unverified" => "replication_lag_unverified",
        _ => reason
    };

    private static double? VisibilityLag(SourceRoleFacts role)
    {
        if (role.Role == SourceDatabaseRole.Primary && role.OpenMode == SourceOpenMode.ReadWrite)
        {
            return 0d;
        }

        if (role.Role == SourceDatabaseRole.PhysicalStandby && role.ApplyLag is { } lag)
        {
            return lag.TotalSeconds;
        }

        return null;
    }
}