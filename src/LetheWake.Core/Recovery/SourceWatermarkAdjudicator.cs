using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

public enum SourceWatermarkAction
{
    /// <summary>Safe to record the next source watermark.</summary>
    Advance = 0,
    /// <summary>No progress; nothing is wrong (e.g. no rows observed).</summary>
    Hold = 1,
    /// <summary>Progress is refused; the caller must recheck or escalate instead of skipping.</summary>
    Stall = 2
}

/// <summary>Source-side facts for a DG/time boundary. Supplied by E; the decision itself belongs to C.</summary>
public sealed record SourceTimeFacts
{
    public DateTimeOffset? PreviousWatermark { get; init; }
    public DateTimeOffset? ObservedMax { get; init; }
    /// <summary>DG apply/visibility boundary captured before the read. Null when unavailable.</summary>
    public DateTimeOffset? SafeVisibilityBoundary { get; init; }
    public DateTimeOffset NowUtc { get; init; }
    public TimeSpan ReplicationDelay { get; init; } = TimeSpan.Zero;
    public TimeSpan FutureTolerance { get; init; } = TimeSpan.Zero;
    public int LookbackSeconds { get; init; }
    public DateTimeOffset? InitialFloor { get; init; }
    /// <summary>When true a missing DG boundary is a stall (never "assume now").</summary>
    public bool BoundaryRequired { get; init; }
    public TimeSpan RecheckDelay { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed record SourceTimeDecision
{
    public required SourceWatermarkAction Action { get; init; }
    public required string ReasonCode { get; init; }
    public DateTimeOffset? NextWatermark { get; init; }
    public DateTimeOffset? EffectiveBoundary { get; init; }
    public DateTimeOffset? NextReadSince { get; init; }
    public DateTimeOffset? RecheckAfterUtc { get; init; }
    public bool MayAdvance => Action == SourceWatermarkAction.Advance;
    public bool RecheckRequired => Action == SourceWatermarkAction.Stall;
    public RecoveryNextAction NextAction => Action switch
    {
        SourceWatermarkAction.Advance => RecoveryNextAction.CommitProgress,
        SourceWatermarkAction.Hold => RecoveryNextAction.None,
        _ => RecoveryNextAction.Recheck
    };
}

/// <summary>Ordered MLOG sequence facts. A hole is never skipped by taking the maximum sequence.</summary>
public sealed record MlogWindowFacts
{
    /// <summary>Configured non-zero start position (for example 5000). Never assumed to be 1.</summary>
    public long? InitialSequence { get; init; }
    public long? LastAppliedSequence { get; init; }
    public long? FirstObservedSequence { get; init; }
    /// <summary>Largest sequence such that every sequence from the start through it was observed.</summary>
    public long? LastContiguousSequence { get; init; }
    public long? MaxObservedSequence { get; init; }
    /// <summary>Upper sequence proven safe against late commits. Null means unknown -> conservative stall.</summary>
    public long? SafeBoundarySequence { get; init; }
    public bool WindowComplete { get; init; }
    /// <summary>A gap still exists after the allowed rechecks.</summary>
    public bool PersistentHole { get; init; }
    public long RowsObserved { get; init; }
    public TimeSpan RecheckDelay { get; init; } = TimeSpan.FromSeconds(30);
    public DateTimeOffset NowUtc { get; init; }
}

public sealed record MlogWatermarkDecision
{
    public required SourceWatermarkAction Action { get; init; }
    public required string ReasonCode { get; init; }
    public long? NextSequence { get; init; }
    public long? BaseSequence { get; init; }
    public long? SafeBoundarySequence { get; init; }
    public long? FirstHoleSequence { get; init; }
    public bool RecheckRequired { get; init; }
    public bool ManualReviewRequired { get; init; }
    public DateTimeOffset? RecheckAfterUtc { get; init; }
    public bool MayAdvance => Action == SourceWatermarkAction.Advance;
    public bool MayAcknowledgeSourceLog => Action == SourceWatermarkAction.Advance;
    public bool MayPurgeSourceLog => Action == SourceWatermarkAction.Advance && BaseSourceWindowClosed;
    /// <summary>Purge is only ever allowed after a completed, safely bounded and fully contiguous window.</summary>
    public bool BaseSourceWindowClosed { get; init; }

    public RecoveryNextAction NextAction =>
        ManualReviewRequired ? RecoveryNextAction.ManualReview :
        RecheckRequired ? RecoveryNextAction.Recheck :
        Action == SourceWatermarkAction.Advance ? RecoveryNextAction.CommitProgress : RecoveryNextAction.None;
}

/// <summary>
/// Pure watermark adjudication for source facts. Time rules reject future values and values ahead of
/// the DG visibility boundary; MLOG rules preserve non-zero starts, never skip a hole and stall when
/// no safe boundary exists, returning a recheck (or manual-review) exit instead of advancing.
/// </summary>
public static class SourceWatermarkAdjudicator
{
    public static SourceTimeDecision DecideTime(SourceTimeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var delay = facts.ReplicationDelay < TimeSpan.Zero ? TimeSpan.Zero : facts.ReplicationDelay;
        var effective = facts.SafeVisibilityBoundary ?? (facts.BoundaryRequired ? null : facts.NowUtc - delay);

        if (facts.ObservedMax is null)
        {
            return new SourceTimeDecision
            {
                Action = SourceWatermarkAction.Hold,
                ReasonCode = "no_source_time_observed",
                NextWatermark = facts.PreviousWatermark,
                EffectiveBoundary = effective
            };
        }

        if (effective is null)
        {
            return new SourceTimeDecision
            {
                Action = SourceWatermarkAction.Stall,
                ReasonCode = "source_boundary_unavailable",
                NextWatermark = facts.PreviousWatermark,
                RecheckAfterUtc = facts.NowUtc + facts.RecheckDelay
            };
        }

        if (facts.ObservedMax > facts.NowUtc + facts.FutureTolerance)
        {
            return new SourceTimeDecision
            {
                Action = SourceWatermarkAction.Stall,
                ReasonCode = "source_time_in_future",
                NextWatermark = facts.PreviousWatermark,
                EffectiveBoundary = effective,
                RecheckAfterUtc = facts.NowUtc + facts.RecheckDelay
            };
        }

        if (facts.ObservedMax > effective)
        {
            return new SourceTimeDecision
            {
                Action = SourceWatermarkAction.Stall,
                ReasonCode = "source_time_ahead_of_boundary",
                NextWatermark = facts.PreviousWatermark,
                EffectiveBoundary = effective,
                RecheckAfterUtc = facts.NowUtc + facts.RecheckDelay
            };
        }

        var observed = facts.ObservedMax.Value;
        var next = facts.PreviousWatermark is { } previous && previous > observed
            ? previous
            : observed;
        var since = Since(next, facts.LookbackSeconds, facts.InitialFloor);
        var unchanged = facts.PreviousWatermark == next;

        return new SourceTimeDecision
        {
            Action = unchanged ? SourceWatermarkAction.Hold : SourceWatermarkAction.Advance,
            ReasonCode = unchanged ? "watermark_unchanged" : "source_time_visible",
            NextWatermark = next,
            EffectiveBoundary = effective,
            NextReadSince = since
        };
    }

    public static MlogWatermarkDecision DecideMlog(MlogWindowFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var baseSequence = facts.LastAppliedSequence ?? facts.InitialSequence;
        if (baseSequence is null)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Stall, "mlog_initial_sequence_required",
                recheck: false, manual: true);
        }

        if (facts.SafeBoundarySequence is null)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Stall, "mlog_boundary_unavailable",
                recheck: true, manual: false);
        }

        if (facts.PersistentHole)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Stall, "mlog_sequence_gap_persistent",
                recheck: false, manual: true) with { FirstHoleSequence = Hole(facts, baseSequence.Value) };
        }

        if (facts.RowsObserved == 0 && facts.FirstObservedSequence is null)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Hold, "mlog_no_rows", recheck: false, manual: false);
        }

        var hole = Hole(facts, baseSequence.Value);
        if (hole is not null)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Stall, "mlog_sequence_gap",
                recheck: true, manual: false) with { FirstHoleSequence = hole };
        }

        if (facts.LastContiguousSequence is not { } contiguous)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Stall, "mlog_contiguity_unknown",
                recheck: true, manual: false);
        }

        if (contiguous <= baseSequence)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Hold, "mlog_watermark_unchanged",
                recheck: false, manual: false);
        }

        var next = Math.Min(contiguous, facts.SafeBoundarySequence.Value);
        if (next <= baseSequence)
        {
            return Mlog(baseSequence, facts, SourceWatermarkAction.Stall, "mlog_boundary_behind_watermark",
                recheck: true, manual: false);
        }

        var decision = Mlog(baseSequence, facts, SourceWatermarkAction.Advance, "mlog_contiguous_advanced",
            recheck: false, manual: false);
        return decision with
        {
            NextSequence = next,
            BaseSourceWindowClosed = facts.WindowComplete && next == contiguous
        };
    }

    /// <summary>The combined gate: a source advance is only meaningful while the batch ledger is clear.</summary>
    public static bool MayAdvance(RecoveryLedger ledger, SourceTimeDecision time) =>
        ledger is not null && ledger.Clear && time.MayAdvance;

    public static bool MayAdvance(RecoveryLedger ledger, MlogWatermarkDecision mlog) =>
        ledger is not null && ledger.Clear && mlog.MayAdvance;

    /// <summary>Lookback-widened start of the next read window, bounded by the initial floor.</summary>
    public static DateTimeOffset NextReadSince(DateTimeOffset watermark, int lookbackSeconds, DateTimeOffset? initialFloor) =>
        Since(watermark, lookbackSeconds, initialFloor);

    private static long? Hole(MlogWindowFacts facts, long baseSequence)
    {
        if (facts.FirstObservedSequence is { } first && first > baseSequence + 1) return baseSequence + 1;

        if (facts.LastContiguousSequence is not { } contiguous) return null;
        if (contiguous < baseSequence) return null;
        if (facts.MaxObservedSequence is { } max && max > contiguous && contiguous >= baseSequence)
        {
            return contiguous + 1;
        }

        return null;
    }

    private static MlogWatermarkDecision Mlog(long? baseSequence, MlogWindowFacts facts, SourceWatermarkAction action,
        string reason, bool recheck, bool manual) => new()
    {
        Action = action,
        ReasonCode = reason,
        BaseSequence = baseSequence,
        SafeBoundarySequence = facts.SafeBoundarySequence,
        RecheckRequired = recheck,
        ManualReviewRequired = manual,
        RecheckAfterUtc = recheck || manual ? facts.NowUtc + facts.RecheckDelay : null
    };

    private static DateTimeOffset Since(DateTimeOffset next, int lookbackSeconds, DateTimeOffset? floor)
    {
        var ticks = (long)Math.Max(0, lookbackSeconds) * TimeSpan.TicksPerSecond;
        var since = new DateTimeOffset(next.Ticks - ticks, next.Offset);
        return floor is { } f && since < f ? f : since;
    }
}