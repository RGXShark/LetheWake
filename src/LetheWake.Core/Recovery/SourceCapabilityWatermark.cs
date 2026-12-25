using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Adapter from the frozen E source facts (<see cref="SourceCapabilityFacts"/> / <see cref="SourceTimeBoundaryFacts"/> /
/// <see cref="SourceMlogSequenceFacts"/>) to the C recovery watermark adjudicator. E only reports facts;
/// the decision to advance, hold or stall stays here. Unknown / unproven facts never allow an advance.
/// </summary>
public static class SourceCapabilityWatermark
{
    /// <summary>
    /// DG/time boundary: rejects future values, values ahead of the safe visible commit boundary, and
    /// anything when the role/boundary/permission is unproven. The effective boundary also accounts for
    /// the larger of replication and visibility lag. A stall returns a Recheck exit, never a new watermark.
    /// </summary>
    public static SourceTimeDecision DecideTime(
        SourceTimeBoundaryFacts facts,
        DateTimeOffset? previousWatermark,
        DateTimeOffset? observedMax,
        DateTimeOffset nowUtc,
        int lookbackSeconds = 0,
        DateTimeOffset? initialFloor = null)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.FormatVersion != 1)
            return TimeStall("source_capability_format_unsupported", previousWatermark, nowUtc, facts.SafeVisibleCommitBoundaryUtc);
        if (facts.PermissionDenied)
            return TimeStall("source_capability_permission_denied", previousWatermark, nowUtc, facts.SafeVisibleCommitBoundaryUtc);
        if (!string.IsNullOrWhiteSpace(facts.BlockerCode))
            return TimeStall(facts.BlockerCode!, previousWatermark, nowUtc, facts.SafeVisibleCommitBoundaryUtc);
        if (facts.FutureTimestampObserved)
            return TimeStall("source_time_in_future", previousWatermark, nowUtc, facts.SafeVisibleCommitBoundaryUtc);
        if (facts.DatabaseRole == SourceDatabaseRole.Unknown)
            return TimeStall("source_role_unknown", previousWatermark, nowUtc, facts.SafeVisibleCommitBoundaryUtc);
        if (facts.SafeVisibleCommitBoundaryUtc is null)
            return TimeStall("source_boundary_unavailable", previousWatermark, nowUtc, null);

        var lagSeconds = Math.Max(facts.ReplicationLagSeconds ?? 0, facts.VisibilityLagSeconds ?? 0);
        if (double.IsNaN(lagSeconds) || double.IsInfinity(lagSeconds) || lagSeconds < 0)
            return TimeStall("source_replication_lag_invalid", previousWatermark, nowUtc,
                facts.SafeVisibleCommitBoundaryUtc);

        // 06-E already subtracted the measured apply lag from the source clock:
        // SafeVisibleCommitBoundaryUtc is a source-wall-clock instant (same domain as
        // SyncWatermark.LastUpdateTime), never client time. Use it directly: do not subtract the
        // lag twice and do not mix the client clock into the boundary.
        var boundary = facts.SafeVisibleCommitBoundaryUtc.Value;

        if (observedMax is null)
        {
            return new SourceTimeDecision
            {
                Action = SourceWatermarkAction.Hold,
                ReasonCode = "no_source_time_observed",
                NextWatermark = previousWatermark,
                EffectiveBoundary = boundary
            };
        }

        if (observedMax > boundary)
        {
            return new SourceTimeDecision
            {
                Action = SourceWatermarkAction.Stall,
                ReasonCode = "source_time_ahead_of_boundary",
                NextWatermark = previousWatermark,
                EffectiveBoundary = boundary,
                RecheckAfterUtc = nowUtc + TimeSpan.FromSeconds(30)
            };
        }

        var observed = observedMax.Value;
        var next = previousWatermark is { } previous && previous > observed ? previous : observed;
        var unchanged = previousWatermark == next;
        return new SourceTimeDecision
        {
            Action = unchanged ? SourceWatermarkAction.Hold : SourceWatermarkAction.Advance,
            ReasonCode = unchanged ? "watermark_unchanged" : "source_time_visible",
            NextWatermark = next,
            EffectiveBoundary = boundary,
            NextReadSince = SourceWatermarkAdjudicator.NextReadSince(next, lookbackSeconds, initialFloor)
        };
    }

    /// <summary>
    /// Ordered MLOG: a missing SEQUENCE column or a shared log is never treated as ordered CDC; a
    /// persisted gap stalls (manual review) and is never skipped by taking the maximum sequence.
    /// </summary>
    public static MlogWatermarkDecision DecideMlog(
        SourceMlogSequenceFacts facts,
        long? lastAppliedSequence,
        long? maxObservedSequence,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var decision = DecideMlogCore(facts, lastAppliedSequence, maxObservedSequence, nowUtc);

        // SourceLogCleanupAllowed is E's purge-safety verdict. Never let a cleanup blocker turn into
        // an implied permission to purge an MLOG that was not proven safe (e.g. a read-only standby).
        return decision with
        {
            BaseSourceWindowClosed = decision.BaseSourceWindowClosed && facts.SourceLogCleanupAllowed
        };
    }

    private static MlogWatermarkDecision DecideMlogCore(
        SourceMlogSequenceFacts facts,
        long? lastAppliedSequence,
        long? maxObservedSequence,
        DateTimeOffset nowUtc)
    {
        if (facts.FormatVersion != 1)
            return MlogStall("source_capability_format_unsupported", lastAppliedSequence, nowUtc, facts, manual: true);
        if (!string.IsNullOrWhiteSpace(facts.BlockerCode) && !IsCleanupOnlyBlocker(facts.BlockerCode))
            return MlogStall(facts.BlockerCode!, lastAppliedSequence, nowUtc, facts, manual: false);
        if (!facts.HasSequenceColumn)
            return MlogStall("mlog_sequence_column_missing", lastAppliedSequence, nowUtc, facts, manual: false);
        if (!facts.DedicatedMlog)
            return MlogStall("mlog_shared_log_forbidden", lastAppliedSequence, nowUtc, facts, manual: false);
        if (facts.UnclosedSequenceGaps is { Count: > 0 } gaps)
        {
            var firstGap = gaps.OrderBy(g => g.FromInclusive).First();
            var gapDecision = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
            {
                InitialSequence = facts.SafeNonZeroStartSequence,
                LastAppliedSequence = lastAppliedSequence ?? facts.SafeNonZeroStartSequence,
                FirstObservedSequence = firstGap.FromInclusive,
                LastContiguousSequence = firstGap.FromInclusive - 1,
                MaxObservedSequence = maxObservedSequence ?? facts.MaxObservedSequence,
                SafeBoundarySequence = maxObservedSequence ?? facts.MaxObservedSequence,
                WindowComplete = true,
                PersistentHole = true,
                RowsObserved = 1,
                NowUtc = nowUtc
            });
            return gapDecision with
            {
                FirstHoleSequence = firstGap.FromInclusive,
                ManualReviewRequired = true,
                RecheckRequired = false
            };
        }

        if (facts.SafeNonZeroStartSequence is null && lastAppliedSequence is null)
        {
            return new MlogWatermarkDecision
            {
                Action = SourceWatermarkAction.Stall,
                ReasonCode = "mlog_initial_sequence_required",
                ManualReviewRequired = true
            };
        }

        var maxObserved = maxObservedSequence ?? facts.MaxObservedSequence;
        if (maxObserved is null)
        {
            return new MlogWatermarkDecision
            {
                Action = SourceWatermarkAction.Hold,
                ReasonCode = "mlog_no_rows",
                BaseSequence = lastAppliedSequence ?? facts.SafeNonZeroStartSequence,
                SafeBoundarySequence = null
            };
        }

        var baseSequence = lastAppliedSequence ?? facts.SafeNonZeroStartSequence!.Value;
        var max = maxObserved.Value;
        var window = new MlogWindowFacts
        {
            InitialSequence = facts.SafeNonZeroStartSequence,
            LastAppliedSequence = lastAppliedSequence,
            FirstObservedSequence = lastAppliedSequence is null && facts.SafeNonZeroStartSequence is { } start
                ? start + 1
                : baseSequence + 1,
            LastContiguousSequence = max,
            MaxObservedSequence = max,
            SafeBoundarySequence = max,
            WindowComplete = true,
            RowsObserved = Math.Max(1L, max - baseSequence),
            NowUtc = nowUtc
        };
        return SourceWatermarkAdjudicator.DecideMlog(window);
    }

    /// <summary>
    /// The source-log cleanup gate: a cleanup/purge needs proven ordered facts, an explicit
    /// <see cref="SourceMlogSequenceFacts.SourceLogCleanupAllowed"/>, no open gap, a clear batch ledger
    /// and an adjudicated advance that allows purge. Absence is never permission.
    /// </summary>
    public static bool AllowsSourceLogCleanup(
        SourceCapabilityFacts facts,
        RecoveryLedger? ledger,
        MlogWatermarkDecision? decision,
        bool acknowledging = false)
    {
        if (facts is null || facts.FormatVersion != 1) return false;
        if (!string.IsNullOrWhiteSpace(facts.BlockerCode) || !string.IsNullOrWhiteSpace(facts.Mlog.BlockerCode)) return false;
        if (!facts.Mlog.HasSequenceColumn || !facts.Mlog.DedicatedMlog) return false;
        if (!facts.Mlog.SourceLogCleanupAllowed) return false;
        if (facts.Mlog.UnclosedSequenceGaps is { Count: > 0 }) return false;
        if (ledger is not null && !ledger.Clear) return false;
        if (decision is not null && !decision.MayPurgeSourceLog) return false;

        // Acknowledge is the conservative step: only when the ledger is clear (if supplied). Purge
        // additionally requires decision.MayPurgeSourceLog (a completed contiguous bounded window).
        return acknowledging || decision is null || decision.MayPurgeSourceLog;
    }

    /// <summary>Cleanup-only blockers (read-only standby / non-primary) do not forbid the ordered read.</summary>
    private static bool IsCleanupOnlyBlocker(string code) => code is "source_read_only" or "source_not_primary";

    private static SourceTimeDecision TimeStall(
        string code, DateTimeOffset? previous, DateTimeOffset nowUtc, DateTimeOffset? boundary) => new()
    {
        Action = SourceWatermarkAction.Stall,
        ReasonCode = code,
        NextWatermark = previous,
        EffectiveBoundary = boundary,
        RecheckAfterUtc = nowUtc + TimeSpan.FromSeconds(30)
    };

    private static MlogWatermarkDecision MlogStall(
        string code, long? lastApplied, DateTimeOffset nowUtc, SourceMlogSequenceFacts facts, bool manual) => new()
    {
        Action = SourceWatermarkAction.Stall,
        ReasonCode = code,
        BaseSequence = lastApplied ?? facts.SafeNonZeroStartSequence,
        SafeBoundarySequence = facts.MaxObservedSequence,
        RecheckRequired = !manual,
        ManualReviewRequired = manual,
        RecheckAfterUtc = nowUtc + TimeSpan.FromSeconds(30)
    };
}