using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Immutable snapshot of the visible MLOG sequence range observed at one instant:
/// <see cref="MinSequence"/> and <see cref="MaxSequence"/> are the lowest/highest visible
/// SEQUENCE$$ values and <see cref="RowCount"/> is the number of visible MLOG rows. Any member
/// is null when the probe did not observe it. These are observations only: none of them is a
/// proven safe start and none may ever be substituted for SafeNonZeroStartSequence.
/// </summary>
public readonly record struct MlogCoverageObservation(long? MinSequence, long? MaxSequence, long? RowCount)
{
    public static MlogCoverageObservation From(SourceMlogSequenceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return new(facts.MinObservedSequence, facts.MaxObservedSequence, facts.ObservedRowCount);
    }

    /// <summary>Reads the run-time observation attached to a persisted/resumed boundary.</summary>
    public static MlogCoverageObservation From(SyncWatermark? watermark) =>
        watermark is null
            ? default
            : new(watermark.ObservedMinSequence, watermark.ObservedMaxSequence, watermark.ObservedRowCount);

    public bool HasAnyObservation =>
        MinSequence is not null || MaxSequence is not null || RowCount is not null;

    /// <summary>
    /// A persisted observation exists when the minimum visible sequence or the visible row count
    /// was stored. A boundary written before these fields existed carries neither.
    /// </summary>
    public bool HasPersistedObservation => MinSequence is not null || RowCount is not null;
}

/// <summary>
/// 06 fix03: pure two-instant MLOG coverage continuity rules. An anchor <c>A</c> is the admitted
/// exclusive checkpoint (the run still needs the log prefix starting at <c>A + 1</c>). The
/// baseline is the observation taken at admission (or persisted by the interrupted run) and the
/// current observation is the fresh MLOG range. The rules distinguish a normal append, a stable
/// range and cleanup of history that is irrelevant to the anchor from loss of the required prefix.
/// No rule ever derives a safe start from MIN/MAX/COUNT: SafeNonZeroStartSequence is a separate,
/// independently proven fact that, when it is at or below the anchor, overrides the comparison.
/// </summary>
public static class MlogCoveragePolicy
{
    /// <summary>
    /// Overflow-safe equivalent of <c>sequence &gt; anchor + 1</c> (true only when the sequence is
    /// beyond the next needed sequence above the anchor). With <paramref name="anchor"/> at
    /// <see cref="long.MaxValue"/> this is always false; a <see cref="long.MinValue"/> sequence
    /// never reaches the subtraction.
    /// </summary>
    public static bool ExceedsAnchorPrefix(long sequence, long anchor) =>
        sequence > anchor && sequence - 1 > anchor;

    /// <summary>
    /// An independently proven safe start at or below the anchor proves the whole suffix from
    /// anchor + 1 on, so the two-instant observation comparison does not apply.
    /// </summary>
    public static bool IsIndependentlyProven(SourceMlogSequenceFacts facts, long anchor)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.SafeNonZeroStartSequence is { } safeStart && safeStart <= anchor;
    }

    /// <summary>
    /// Admission-time coverage check for a resumed full boundary that carries a persisted
    /// observation. Returns a machine blocker code, or null when the persisted coverage holds.
    /// Evaluation order: independent proof, range unobservable, lost observation, required prefix
    /// disappeared, formerly non-empty above-anchor range became empty, empty-log jump, late
    /// commit at/below the anchor.
    /// </summary>
    public static string? EvaluatePersistedResume(
        MlogCoverageObservation baseline,
        SourceMlogSequenceFacts current,
        long anchor)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (IsIndependentlyProven(current, anchor))
        {
            return null;
        }

        if (current.ObservedRangeUnavailable)
        {
            return MlogBoundaryAdjudicator.CoverageUnobservable;
        }

        var observed = MlogCoverageObservation.From(current);
        if (!observed.HasPersistedObservation)
        {
            // The persisted baseline existed (min or count); the fresh observation lost both.
            return MlogBoundaryAdjudicator.CoverageUnproven;
        }

        return CompareCoverage(baseline, observed, anchor);
    }

    /// <summary>
    /// Admission-time coverage check for an old-format resumed boundary without a persisted
    /// observation. There is no baseline to compare with: a high static MIN, an unobservable
    /// range or no independent safe start at/below the anchor leaves the coverage unproven and
    /// stops for review (never adopts the shortened range as a new baseline).
    /// </summary>
    public static string? EvaluateLegacyResume(SourceMlogSequenceFacts current, long anchor)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (IsIndependentlyProven(current, anchor))
        {
            return null;
        }

        if (current.ObservedRangeUnavailable)
        {
            return MlogBoundaryAdjudicator.CoverageUnobservable;
        }

        var observed = MlogCoverageObservation.From(current);
        if (observed.MinSequence is { } curMin && ExceedsAnchorPrefix(curMin, anchor))
        {
            return MlogBoundaryAdjudicator.ResumeCoverageUnproven;
        }

        return null;
    }

    /// <summary>
    /// Commit-time two-instant coverage continuity check. <paramref name="baseline"/> is the
    /// admission observation (or the earlier persisted observation of a resumed run) and
    /// <paramref name="fresh"/> is the MLOG facts taken after the full scan. Returns a machine
    /// blocker code, or null when coverage of the required prefix still holds. Stable ranges,
    /// normal appends, cleanup strictly before the anchor and a stable empty log all pass; the
    /// callers keep the admitted anchor and never move it to the observed maximum.
    /// </summary>
    public static string? EvaluateBeforeCommit(
        MlogCoverageObservation baseline,
        SourceMlogSequenceFacts fresh,
        long anchor)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (IsIndependentlyProven(fresh, anchor))
        {
            return null;
        }

        if (fresh.ObservedRangeUnavailable)
        {
            return MlogBoundaryAdjudicator.CoverageUnobservable;
        }

        return CompareCoverage(baseline, MlogCoverageObservation.From(fresh), anchor);
    }

    private static string? CompareCoverage(
        MlogCoverageObservation baseline,
        MlogCoverageObservation current,
        long anchor)
    {
        // 2. The lowest visible sequence moved forward past the next needed sequence.
        if (baseline.MinSequence is { } baseMin && current.MinSequence is { } curMin &&
            curMin > baseMin && ExceedsAnchorPrefix(curMin, anchor))
        {
            return MlogBoundaryAdjudicator.LogPurgedPastBoundary;
        }

        // 3. A previously non-empty range with rows above the anchor became empty.
        if (baseline.RowCount is { } baseCount && baseCount > 0 &&
            (baseline.MaxSequence is null || baseline.MaxSequence > anchor) &&
            current.RowCount == 0)
        {
            return MlogBoundaryAdjudicator.LogPurgedPastBoundary;
        }

        // 4. An empty log now shows rows that start far above the next needed sequence.
        if (baseline.RowCount == 0 && current.RowCount > 0 &&
            current.MinSequence is { } jumpedMin && ExceedsAnchorPrefix(jumpedMin, anchor))
        {
            return MlogBoundaryAdjudicator.CoverageUnproven;
        }

        // 5. The baseline observation itself disappeared while no independent proof exists.
        if ((baseline.MinSequence is not null || baseline.RowCount is not null) &&
            current.MinSequence is null && current.RowCount is null)
        {
            return MlogBoundaryAdjudicator.CoverageUnproven;
        }

        // 6. A lower sequence became visible at or below the admitted anchor (late commit).
        if (baseline.MinSequence is { } admittedMin && current.MinSequence is { } lateMin &&
            lateMin < admittedMin && lateMin <= anchor)
        {
            return MlogBoundaryAdjudicator.LateCommitBelowBoundary;
        }

        return null;
    }
}
