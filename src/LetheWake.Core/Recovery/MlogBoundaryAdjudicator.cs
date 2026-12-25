using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Outcome of the pre-full MLOG boundary adjudication (06, P0-4). <see cref="ProvenReady"/> is the
/// only verdict that lets a full run persist a sequence for ordered incremental continuation.
/// <see cref="FullOnlyIncrementalUnready"/> permits the full scan but requires <c>LastSequence</c>
/// to stay null; <see cref="Blocked"/> must stop the run before its first source read.
/// </summary>
public enum MlogBoundaryVerdict
{
    /// <summary>A start sequence is proven. The full run may proceed and must persist it.</summary>
    ProvenReady = 0,
    /// <summary>No proof: do not read the first batch and do not persist any sequence.</summary>
    Blocked = 1,
    /// <summary>The full scan is allowed, but no incremental start is proven (LastSequence stays null).</summary>
    FullOnlyIncrementalUnready = 2
}

/// <summary>Where a proven full-mode MLOG start sequence came from (never a guessed value).</summary>
public enum MlogBoundaryStartSource
{
    /// <summary>The trusted checkpoint already persisted for this pipeline (no regression).</summary>
    ExistingTrustedCheckpoint = 0,
    /// <summary>The operator-configured <c>InitialSequence</c> (including a legitimate explicit zero).</summary>
    ExplicitInitialSequence = 1,
    /// <summary>The capability probe's <c>SafeNonZeroStartSequence</c> (exclusive checkpoint).</summary>
    ProbedSafeBoundary = 2,
    /// <summary>
    /// The adapter does not implement <c>ISourceCapabilityProbe</c>. Only an existing trusted
    /// checkpoint or an explicit InitialSequence is accepted; an absent value never becomes zero.
    /// </summary>
    LegacyUnprobedAdapter = 3,
    /// <summary>The boundary already admitted for an interrupted full run (resume?.Boundary).</summary>
    ResumedFullBoundary = 4
}

/// <summary>
/// Inputs for the 06 -> 05 full-mode Oracle MLOG boundary decision. <see cref="CurrentCheckpoint"/>
/// is the trusted checkpoint read before the run, <see cref="ResumeBoundary"/> is the boundary of an
/// open full batch (if the run is resuming), and <see cref="Facts"/> is the optional capability
/// probe result captured <em>before</em> any source read. A legacy adapter without the optional
/// probe leaves <see cref="HasCapabilityProbe"/> false and <see cref="Facts"/> null.
/// </summary>
public sealed record MlogBoundaryRequest
{
    public required TableSyncConfig Table { get; init; }
    public SyncWatermark? CurrentCheckpoint { get; init; }
    public SyncWatermark? ResumeBoundary { get; init; }
    public SourceCapabilityFacts? Facts { get; init; }
    public bool HasCapabilityProbe { get; init; }
    public bool AllowFullOnlyIncrementalUnready { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; }
    public string? ProbeFailureCode { get; init; }

    /// <summary>
    /// Optional caller-supplied probe generation for one run. 0 means "not supplied". The
    /// pre-full admission request normally uses 1 and the commit-time request built from a second
    /// <c>ProbeCapabilityFactsAsync</c> call uses a strictly greater value (for example 2). A
    /// revalidation request whose generation is positive and not greater than the admitted one is
    /// stale even if two Windows clock reads fall into the same clock tick.
    /// </summary>
    public int ProbeGeneration { get; init; }
}

/// <summary>
/// Full-mode MLOG boundary decision. <see cref="StartSequence"/> is an exclusive checkpoint that
/// matches <c>OracleMlogSinceSplit.LastSequenceExclusive</c>. <see cref="CoverageProof"/> records
/// the facts/capture instant the decision was based on. A Blocked decision has no start. A
/// FullOnlyIncrementalUnready decision has no start either, so <see cref="WatermarkSequence"/> is
/// null and a full run must not write a `LastSequence` (in particular never `0`).
/// </summary>
public sealed record MlogBoundaryDecision
{
    public required MlogBoundaryVerdict Verdict { get; init; }
    public long? StartSequence { get; init; }
    public MlogBoundaryStartSource? Source { get; init; }
    public string? BlockerCode { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; }
    public string CoverageProof { get; init; } = string.Empty;

    /// <summary>
    /// Immutable snapshot of the capability facts the decision was admitted on. Populated by
    /// <see cref="MlogBoundaryAdjudicator.EvaluateBeforeFull"/> for probed sources; null for a
    /// legacy adapter (no capability probe) or a hand-built decision. <see cref="MlogBoundaryAdjudicator.RevalidateBeforeCommit"/>
    /// compares the fresh facts against this snapshot so it can detect a role switch, a purged
    /// past boundary or a late-committing lower sequence without moving the admitted start.
    /// </summary>
    public SourceCapabilityFacts? InitialFacts { get; init; }

    /// <summary>
    /// The request instance that produced this decision. Reference identity lets commit-time
    /// revalidation reject the frozen pre-scan request object passed back verbatim (which would be
    /// the same old facts, not new evidence).
    /// </summary>
    public MlogBoundaryRequest? InitialRequest { get; init; }

    /// <summary>The <see cref="MlogBoundaryRequest.ProbeGeneration"/> of the admitted request.</summary>
    public int InitialProbeGeneration { get; init; }

    /// <summary>
    /// Coverage baseline admitted for this run: the lowest visible SEQUENCE$$ at admission (or
    /// the earlier persisted observation of a resumed run). This is an observation only and is
    /// never a proven safe start; the admitted <see cref="StartSequence"/> stays the anchor.
    /// </summary>
    public long? AdmittedObservedMinSequence { get; init; }

    /// <summary>Highest visible SEQUENCE$$ of the admitted coverage baseline (observation only).</summary>
    public long? AdmittedObservedMaxSequence { get; init; }

    /// <summary>Visible MLOG row count of the admitted coverage baseline (0 = observed empty log).</summary>
    public long? AdmittedObservedRowCount { get; init; }

    public bool IsBlocked => Verdict == MlogBoundaryVerdict.Blocked;
    public bool IncrementalReady => Verdict == MlogBoundaryVerdict.ProvenReady;
    public bool MayReadFull => Verdict != MlogBoundaryVerdict.Blocked;

    /// <summary>
    /// The only value a full-mode OracleMlog run may persist into <c>SyncWatermark.LastSequence</c>
    /// for this decision: the proven exclusive start, or null when incremental is not ready.
    /// </summary>
    public long? WatermarkSequence => Verdict == MlogBoundaryVerdict.ProvenReady ? StartSequence : null;
}

/// <summary>
/// 06 (P0-4): pure, fail-closed adjudication of the full-mode Oracle MLOG boundary. It runs before
/// the first source read and again before the watermark commit. A missing proof never degrades to
/// zero: the only acceptable starts are an existing trusted checkpoint, an explicit operator
/// InitialSequence (0 included), a probe-proven SafeNonZeroStartSequence, or a resumed boundary
/// revalidated against the current facts. Legacy adapters without the optional capability probe
/// can only use their existing checkpoint or explicit InitialSequence.
/// </summary>
public static class MlogBoundaryAdjudicator
{
    public const string StartBoundaryUnproven = "mlog_start_boundary_unproven";

    /// <summary>Revalidation did not use new evidence (same request object, backwards time or stale generation).</summary>
    public const string RevalidationNotFresh = "mlog_revalidation_not_fresh";

    /// <summary>The database role observed at admission no longer matches the fresh facts.</summary>
    public const string SourceRoleChanged = "mlog_source_role_changed";

    /// <summary>The freshly observed safe start is above the admitted boundary: the log was purged past it.</summary>
    public const string LogPurgedPastBoundary = "mlog_log_purged_past_boundary";

    /// <summary>
    /// The admitted boundary was derived from a probe-proven safe start and fresh facts now show a
    /// lower safe start: a lower sequence became visible after the boundary was admitted.
    /// </summary>
    public const string LateCommitBelowBoundary = "mlog_late_commit_below_boundary";

    /// <summary>
    /// The required MLOG range could not be observed (permission denied, bounds/metadata failure
    /// or a malformed range) and no independent safe start at or below the anchor exists.
    /// </summary>
    public const string CoverageUnobservable = "mlog_coverage_unobservable";

    /// <summary>
    /// The fresh observation no longer proves that the admitted prefix stayed continuously
    /// covered (for example an empty log jumped to a range far above the next needed sequence,
    /// or the admission observation disappeared).
    /// </summary>
    public const string CoverageUnproven = "mlog_coverage_unproven";

    /// <summary>
    /// An old-format resumed boundary carries no persisted observation and the current static
    /// observation cannot prove its coverage: stop for review, never adopt the shortened range.
    /// </summary>
    public const string ResumeCoverageUnproven = "mlog_resume_coverage_unproven";

    /// <summary>The admitted boundary can no longer be substantiated by the fresh facts.</summary>
    public const string BoundaryChanged = "mlog_boundary_changed";

    /// <summary>The candidate watermark does not equal the admitted boundary (or is non-null for full-only).</summary>
    public const string WatermarkMismatch = "mlog_watermark_mismatch";

    /// <summary>The fresh request claims a trusted checkpoint above the admitted boundary.</summary>
    public const string BoundaryRegression = "mlog_boundary_regression";

    /// <summary>True only for the optional ordered-MLOG source strategy this adjudicator governs.</summary>
    public static bool AppliesTo(TableSyncConfig table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.IncrementalStrategy == IncrementalStrategy.OracleMlog;
    }

    /// <summary>
    /// Attaches the observation baseline admitted for this run (the lowest/highest visible
    /// SEQUENCE$$ and the visible row count) to a full-run boundary before the first open batch
    /// is persisted. Only a <see cref="MlogBoundaryVerdict.ProvenReady"/> decision carries an
    /// admission baseline; any other verdict returns the boundary unchanged. For a resumed run
    /// the earlier persisted observation wins over the current probe snapshot. The values are
    /// copied verbatim from the admitted observation only (null stays null) and are never
    /// derived from SafeNonZeroStartSequence, MaxObservedSequence or MIN-1. 05 must clear them
    /// with <see cref="StripRunObservation"/> before the final checkpoint is committed.
    /// </summary>
    public static SyncWatermark AttachAdmittedObservation(SyncWatermark boundary, MlogBoundaryDecision admitted)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        ArgumentNullException.ThrowIfNull(admitted);
        if (admitted.Verdict != MlogBoundaryVerdict.ProvenReady)
        {
            return boundary;
        }

        var observation = AdmittedObservation(admitted);
        if (!observation.HasAnyObservation)
        {
            return boundary;
        }

        return boundary with
        {
            ObservedMinSequence = observation.MinSequence,
            ObservedMaxSequence = observation.MaxSequence,
            ObservedRowCount = observation.RowCount
        };
    }

    /// <summary>
    /// Clears the run-time coverage observation from a checkpoint before it is finally committed:
    /// the persisted checkpoint keeps its existing shape, while only the open TransferBatch
    /// boundary of an in-flight full run carries the Observed* fields.
    /// </summary>
    public static SyncWatermark StripRunObservation(SyncWatermark checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return checkpoint with
        {
            ObservedMinSequence = null,
            ObservedMaxSequence = null,
            ObservedRowCount = null
        };
    }

    /// <summary>
    /// The observation baseline a decision admitted. Decisions produced by
    /// <see cref="EvaluateBeforeFull"/> record it explicitly (persisted resume baseline wins over
    /// the current snapshot); a hand-built legacy decision falls back to its InitialFacts.
    /// </summary>
    private static MlogCoverageObservation AdmittedObservation(MlogBoundaryDecision admitted)
    {
        var recorded = new MlogCoverageObservation(
            admitted.AdmittedObservedMinSequence,
            admitted.AdmittedObservedMaxSequence,
            admitted.AdmittedObservedRowCount);
        if (recorded.HasAnyObservation)
        {
            return recorded;
        }

        return admitted.InitialFacts is { } facts
            ? MlogCoverageObservation.From(facts.Mlog)
            : default(MlogCoverageObservation);
    }

    private static MlogCoverageObservation AdmissionObservation(MlogBoundaryRequest request) =>
        request.HasCapabilityProbe && request.Facts is { } facts
            ? MlogCoverageObservation.From(facts.Mlog)
            : default(MlogCoverageObservation);

    /// <summary>
    /// Admission-time range-availability gate. A required MLOG range that could not be observed
    /// (permission/metadata failure, null row count, malformed bounds) blocks unless an
    /// independently proven safe start at or below the candidate anchor covers the suffix.
    /// </summary>
    private static string? AdmissionCoverageBlocker(MlogBoundaryRequest request, long anchor)
    {
        if (!request.HasCapabilityProbe || request.Facts is not { } facts)
        {
            return null;
        }

        if (facts.Mlog.ObservedRangeUnavailable &&
            !MlogCoveragePolicy.IsIndependentlyProven(facts.Mlog, anchor))
        {
            return CoverageUnobservable;
        }

        return null;
    }

    private static string DescribeCoverage(
        MlogCoverageObservation? baseline,
        SourceMlogSequenceFacts current,
        long anchor)
    {
        var baselineText = baseline is { } admitted
            ? $"base_min={admitted.MinSequence?.ToString() ?? "null"}; " +
              $"base_max={admitted.MaxSequence?.ToString() ?? "null"}; " +
              $"base_rows={admitted.RowCount?.ToString() ?? "null"}; "
            : "base_min=null; base_max=null; base_rows=null; ";
        return $"anchor={anchor}; {baselineText}" +
               $"fresh_min={current.MinObservedSequence?.ToString() ?? "null"}; " +
               $"fresh_max={current.MaxObservedSequence?.ToString() ?? "null"}; " +
               $"fresh_rows={current.ObservedRowCount?.ToString() ?? "null"}; " +
               $"range_unavailable={current.ObservedRangeUnavailable}; " +
               $"independently_proven={MlogCoveragePolicy.IsIndependentlyProven(current, anchor)}";
    }

    /// <summary>
    /// Adjudicates the start of a SyncMode.Full run of an <see cref="IncrementalStrategy.OracleMlog"/>
    /// table. Must be called before the first source read (and before any PUT). A Blocked result
    /// carries a machine-readable <see cref="MlogBoundaryDecision.BlockerCode"/>; callers must
    /// throw without reading/writing. Call <see cref="RevalidateBeforeCommit"/> again with a fresh
    /// request built from freshly observed facts and the candidate watermark before committing.
    /// </summary>
    public static MlogBoundaryDecision EvaluateBeforeFull(MlogBoundaryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Table);
        if (!AppliesTo(request.Table))
        {
            throw new ArgumentException("mlog_boundary_not_applicable", nameof(request));
        }

        // 1. Capability facts gate first: a present probe that is not healthy always wins, even over
        //    an existing (possibly old, fabricated) zero checkpoint.
        var blocker = CapabilityBlocker(request);
        if (blocker is not null)
        {
            return BlockedOrUnready(request, blocker.Value.Code, blocker.Value.Detail);
        }

        long? current = request.CurrentCheckpoint?.LastSequence;
        long? initial = request.Table.InitialSequence;

        // 1b. A checkpoint that is behind the earliest provable log position means the missing
        //     range was purged/skipped: continuing from the old checkpoint would silently skip it
        //     (and taking the probe start would jump forward). Never regress; block for review.
        if (request.HasCapabilityProbe && current is { } trustedNow && trustedNow > 0 &&
            request.Facts is { } observed &&
            observed.Mlog.SafeNonZeroStartSequence is { } earliestProvable &&
            earliestProvable > trustedNow)
        {
            return Blocked(request, "mlog_unclosed_sequence_gaps",
                Describe(request) +
                $"; trusted checkpoint {trustedNow} is behind the earliest provable log start {earliestProvable}");
        }

        // 2. A resumed full run keeps the boundary it already admitted (and the prior decision's
        //    applicability is re-checked against the current facts).
        if (request.ResumeBoundary is { } resumedWatermark)
        {
            var resumed = resumedWatermark.LastSequence;
            if (resumed is null)
            {
                // A resumed full-only run (allowed again) keeps LastSequence null; otherwise block.
                return BlockedOrUnready(request, StartBoundaryUnproven,
                    Describe(request) + "; resumed full boundary holds no sequence (incremental unready)",
                    resumeContinuation: true);
            }

            if (resumed < 0)
            {
                return BlockedOrUnready(request, StartBoundaryUnproven,
                    Describe(request) + $"; resumed boundary {resumed} is negative");
            }

            if (current is { } trusted && resumed < trusted)
            {
                return Blocked(request, BoundaryRegression,
                    Describe(request) + $"; resumed boundary {resumed} < trusted checkpoint {trusted}");
            }

            if (resumed == 0 && initial != 0)
            {
                return BlockedOrUnready(request, StartBoundaryUnproven,
                    Describe(request) + "; resumed zero boundary has no explicit InitialSequence=0 proof");
            }

            // 2b. Cross-process restart: a resumed boundary may carry the observation taken by the
            //     interrupted run. Use that earlier persisted observation as the baseline and
            //     check continuity against the current facts BEFORE admitting the anchor. A
            //     shortened range is never silently adopted as the new baseline.
            var anchor = resumed.Value;
            var admissionObservation = default(MlogCoverageObservation);
            if (request.HasCapabilityProbe && request.Facts is { } resumedFacts)
            {
                var persisted = MlogCoverageObservation.From(resumedWatermark);
                if (persisted.HasPersistedObservation)
                {
                    admissionObservation = persisted;
                    if (MlogCoveragePolicy.EvaluatePersistedResume(persisted, resumedFacts.Mlog, anchor) is { } persistedBlocker)
                    {
                        return Blocked(request, persistedBlocker,
                            Describe(request) + $"; resume boundary last_sequence={anchor} " +
                            $"persisted coverage no longer holds; " +
                            DescribeCoverage(persisted, resumedFacts.Mlog, anchor));
                    }
                }
                else
                {
                    // Legacy (pre-fix03) boundary: no persisted observation to compare with. A
                    // high static MIN or an unobservable range is never treated as a new baseline;
                    // stop for review unless the safe start is independently proven <= anchor.
                    admissionObservation = MlogCoverageObservation.From(resumedFacts.Mlog);
                    if (MlogCoveragePolicy.EvaluateLegacyResume(resumedFacts.Mlog, anchor) is { } legacyBlocker)
                    {
                        return Blocked(request, legacyBlocker,
                            Describe(request) + $"; resume boundary last_sequence={anchor} has no persisted observation; " +
                            DescribeCoverage(null, resumedFacts.Mlog, anchor));
                    }
                }
            }

            return Ready(request, resumed.Value, MlogBoundaryStartSource.ResumedFullBoundary,
                Describe(request) + $"; resume boundary last_sequence={resumed}", admissionObservation);
        }

        // 3. Existing trusted progress is never regressed.
        if (current is { } checkpoint)
        {
            if (checkpoint < 0)
            {
                return Blocked(request, StartBoundaryUnproven,
                    Describe(request) + $"; trusted checkpoint {checkpoint} is negative");
            }

            if (checkpoint > 0)
            {
                var source = request.HasCapabilityProbe
                    ? MlogBoundaryStartSource.ExistingTrustedCheckpoint
                    : MlogBoundaryStartSource.LegacyUnprobedAdapter;
                if (AdmissionCoverageBlocker(request, checkpoint) is { } coverageBlocker)
                {
                    return Blocked(request, coverageBlocker,
                        Describe(request) + $"; trusted checkpoint last_sequence={checkpoint}; " +
                        DescribeCoverage(AdmissionObservation(request), request.Facts!.Mlog, checkpoint));
                }

                return Ready(request, checkpoint, source,
                    Describe(request) + $"; trusted checkpoint last_sequence={checkpoint} retained (no regression)",
                    AdmissionObservation(request));
            }

            // checkpoint == 0: a stored zero is not by itself a proof. Only an explicit operator
            // InitialSequence == 0 is a legitimate zero; otherwise fall through to a fresh proof.
            if (initial == 0)
            {
                if (AdmissionCoverageBlocker(request, 0) is { } coverageBlocker)
                {
                    return Blocked(request, coverageBlocker,
                        Describe(request) + "; explicit InitialSequence=0; " +
                        DescribeCoverage(AdmissionObservation(request), request.Facts!.Mlog, 0));
                }

                return Ready(request, 0, MlogBoundaryStartSource.ExplicitInitialSequence,
                    Describe(request) + "; explicit InitialSequence=0 (operator) underpins stored zero",
                    AdmissionObservation(request));
            }
        }

        // 4. Operator explicit InitialSequence (null != 0; a legitimate explicit zero is accepted).
        if (initial is { } explicitStart)
        {
            if (explicitStart < 0)
            {
                return BlockedOrUnready(request, StartBoundaryUnproven,
                    Describe(request) + $"; explicit InitialSequence={explicitStart} is negative");
            }

            var source = request.HasCapabilityProbe
                ? MlogBoundaryStartSource.ExplicitInitialSequence
                : MlogBoundaryStartSource.LegacyUnprobedAdapter;
            if (AdmissionCoverageBlocker(request, explicitStart) is { } coverageBlocker)
            {
                return Blocked(request, coverageBlocker,
                    Describe(request) + $"; explicit InitialSequence={explicitStart}; " +
                    DescribeCoverage(AdmissionObservation(request), request.Facts!.Mlog, explicitStart));
            }

            return Ready(request, explicitStart, source,
                Describe(request) + $"; explicit InitialSequence={explicitStart}", AdmissionObservation(request));
        }

        // 5. Probe-proven safe start (never MAX(SEQUENCE$$), never MIN visible unless the probe
        //    proved the whole visible range; never a hard-coded value).
        if (request.HasCapabilityProbe && request.Facts is { } facts &&
            facts.Mlog.SafeNonZeroStartSequence is { } safeStart)
        {
            return Ready(request, safeStart, MlogBoundaryStartSource.ProbedSafeBoundary,
                Describe(request) + $"; probe safe_start={safeStart}", AdmissionObservation(request));
        }

        // 6. No proof. Either stop before the first read, or (explicit opt-in, no trusted positive
        //    progress would be discarded) finish full-only with LastSequence = null.
        if (request.HasCapabilityProbe && request.Facts is { } exhaustedFacts &&
            exhaustedFacts.Mlog.ObservedRangeUnavailable)
        {
            // No anchor exists at all and the range could not be observed; report the coverage
            // code rather than a generic start-boundary code.
            return Blocked(request, CoverageUnobservable,
                Describe(request) + "; no anchor and the range observation is unavailable; " +
                DescribeCoverage(default(MlogCoverageObservation), exhaustedFacts.Mlog, 0));
        }

        return BlockedOrUnready(request, StartBoundaryUnproven,
            Describe(request) + "; no trusted checkpoint, explicit InitialSequence or probe-proven safe boundary");
    }

    /// <summary>Alias kept for callers using the earlier working name (same contract).</summary>
    public static MlogBoundaryDecision AdjudicateFullStart(MlogBoundaryRequest request) =>
        EvaluateBeforeFull(request);

    /// <summary>
    /// Commit-time revalidation against NEW evidence. <paramref name="admitted"/> is the decision
    /// returned by <see cref="EvaluateBeforeFull"/> before the scan; <paramref name="freshRequest"/>
    /// must be rebuilt from a second capability probe taken after the transfer and a new
    /// <see cref="MlogBoundaryRequest.CapturedAtUtc"/> / <see cref="MlogBoundaryRequest.ProbeGeneration"/>.
    /// The admitted <see cref="MlogBoundaryDecision.StartSequence"/> is the anchor: a higher
    /// <c>MaxObservedSequence</c> never moves the commit watermark (the returned decision always
    /// carries the admitted start). The old 3-argument signature is unchanged for 05.
    ///
    /// Rejection order: stale evidence (<c>mlog_revalidation_not_fresh</c>), capability facts
    /// (sequence column, shared log, permission, probe failure, gaps, any non cleanup-only
    /// blocker), source role switch (<c>mlog_source_role_changed</c>), boundary drift
    /// (<c>mlog_log_purged_past_boundary</c>, <c>mlog_late_commit_below_boundary</c> or
    /// <c>mlog_boundary_changed</c>), then the candidate watermark
    /// (<c>mlog_watermark_mismatch</c>), and finally the two-instant coverage continuity check
    /// (<c>mlog_coverage_unobservable</c>, <c>mlog_coverage_unproven</c>,
    /// <c>mlog_log_purged_past_boundary</c> or <c>mlog_late_commit_below_boundary</c>) unless the
    /// fresh facts independently prove a safe start at/below the anchor. For an admitted
    /// <see cref="MlogBoundaryVerdict.FullOnlyIncrementalUnready"/> the candidate must stay null
    /// and the boundary must stay unproven.
    /// </summary>
    public static MlogBoundaryDecision RevalidateBeforeCommit(
        MlogBoundaryDecision admitted,
        MlogBoundaryRequest freshRequest,
        long? candidateLastSequence = null)
    {
        ArgumentNullException.ThrowIfNull(admitted);
        ArgumentNullException.ThrowIfNull(freshRequest);
        ArgumentNullException.ThrowIfNull(freshRequest.Table);

        if (admitted.Verdict == MlogBoundaryVerdict.Blocked)
        {
            return admitted;
        }

        if (!AppliesTo(freshRequest.Table))
        {
            throw new ArgumentException("mlog_boundary_not_applicable", nameof(freshRequest));
        }

        // Decisions admitted without a capability-probe snapshot (legacy adapter or a hand-built
        // decision) keep the previous strictly comparative recheck. Every decision produced by
        // EvaluateBeforeFull for a probed source carries InitialFacts and uses the anchored rules.
        if (admitted.InitialFacts is null)
        {
            return LegacyRevalidate(admitted, freshRequest, candidateLastSequence);
        }

        // Commit-time evidence must be NEW evidence. The frozen pre-scan request object passed
        // back verbatim, a backwards clock, or a non-advancing positive probe generation is stale.
        // Equal timestamps are accepted for a newly built request (for example generation 2 after
        // 1): on Windows two UtcNow reads can fall in the same tick during fast in-memory tests.
        if (freshRequest.HasCapabilityProbe && IsStaleRevalidation(admitted, freshRequest))
        {
            return Blocked(freshRequest, RevalidationNotFresh,
                Describe(freshRequest) +
                $"; fresh capture={freshRequest.CapturedAtUtc:O} generation={freshRequest.ProbeGeneration} " +
                $"is not newer evidence than admitted capture={admitted.CapturedAtUtc:O} generation={admitted.InitialProbeGeneration}");
        }

        if (!freshRequest.HasCapabilityProbe)
        {
            return Blocked(freshRequest, BoundaryChanged,
                Describe(freshRequest) + "; admission used capability probe facts but the fresh request has no capability probe");
        }

        // 1. The fresh facts must still be valid for an ordered MLOG read. This runs before any
        //    comparison with the admitted boundary so a lost capability wins over a boundary check.
        var capability = CapabilityBlocker(freshRequest);
        if (capability is not null)
        {
            return Blocked(freshRequest, capability.Value.Code, capability.Value.Detail + "; commit revalidation");
        }

        var initial = admitted.InitialFacts;
        var fresh = freshRequest.Facts!; // CapabilityBlocker returned a blocker when facts were null.

        // 2. Role switch protection: a Primary/PhysicalStandby admission cannot be revalidated
        //    against facts observed from another (or an unknown) role.
        var initialRole = initial.TimeBoundary.DatabaseRole;
        var freshRole = fresh.TimeBoundary.DatabaseRole;
        if (initialRole != SourceDatabaseRole.Unknown && freshRole != initialRole)
        {
            return Blocked(freshRequest, SourceRoleChanged,
                Describe(freshRequest) + $"; database role changed from {initialRole} to {freshRole}");
        }

        if (admitted.Verdict == MlogBoundaryVerdict.FullOnlyIncrementalUnready)
        {
            return RevalidateUnready(freshRequest, candidateLastSequence);
        }

        var start = admitted.StartSequence;
        if (start is null || admitted.Source is null)
        {
            return Blocked(freshRequest, BoundaryChanged,
                Describe(freshRequest) + "; admitted ProvenReady decision has no anchored start sequence");
        }

        // 3-5. Anchor on the boundary admitted before the scan. New higher sequences are normal
        // append activity: they never move the commit watermark. A lower safe start on a
        // probe-proven boundary is the late-commit prefix counterexample; a higher safe start
        // means the log was purged past the admitted boundary.
        var freshSafe = fresh.Mlog.SafeNonZeroStartSequence;
        if (freshSafe is { } safe)
        {
            if (safe > start.Value)
            {
                return Blocked(freshRequest, LogPurgedPastBoundary,
                    Describe(freshRequest) + $"; fresh safe_start={safe} is above admitted start={start.Value}");
            }

            if (safe < start.Value && admitted.Source == MlogBoundaryStartSource.ProbedSafeBoundary)
            {
                return Blocked(freshRequest, LateCommitBelowBoundary,
                    Describe(freshRequest) + $"; fresh safe_start={safe} is below admitted probed start={start.Value}; " +
                    "a lower sequence became visible after the boundary was admitted");
            }
        }
        else if (admitted.Source == MlogBoundaryStartSource.ProbedSafeBoundary)
        {
            return Blocked(freshRequest, BoundaryChanged,
                Describe(freshRequest) + "; fresh facts no longer prove a safe start for the admitted probed boundary");
        }

        // A trusted checkpoint that appeared above the admitted boundary while this run was in
        // flight must not be regressed by committing the older anchor.
        if (freshRequest.CurrentCheckpoint?.LastSequence is { } current && current > start.Value)
        {
            return Blocked(freshRequest, BoundaryRegression,
                Describe(freshRequest) + $"; trusted checkpoint {current} is above admitted start={start.Value}");
        }

        if (candidateLastSequence != start)
        {
            return Blocked(freshRequest, WatermarkMismatch,
                Describe(freshRequest) +
                $"; candidate LastSequence={candidateLastSequence?.ToString() ?? "null"} != admitted start={start.Value}");
        }

        // 6. Two-instant coverage continuity on the admitted anchor. Every pre-existing guard has
        //    passed. The comparison is skipped only when the fresh facts independently prove a
        //    safe start at/below the anchor; it never moves the anchor to the observed maximum.
        var admittedObservation = AdmittedObservation(admitted);
        if (MlogCoveragePolicy.EvaluateBeforeCommit(admittedObservation, fresh.Mlog, start.Value) is { } coverageBlocker)
        {
            return Blocked(freshRequest, coverageBlocker,
                Describe(freshRequest) + $"; commit coverage revalidation blocked; " +
                DescribeCoverage(admittedObservation, fresh.Mlog, start.Value));
        }

        return Ready(freshRequest, start.Value, admitted.Source.Value,
            Describe(freshRequest) +
            $"; commit revalidation anchored on admitted start={start.Value}; " +
            $"fresh max_observed={fresh.Mlog.MaxObservedSequence?.ToString() ?? "null"} does not move the boundary",
            admittedObservation);
    }

    private static bool IsStaleRevalidation(MlogBoundaryDecision admitted, MlogBoundaryRequest freshRequest)
    {
        if (admitted.InitialRequest is not null && ReferenceEquals(freshRequest, admitted.InitialRequest))
        {
            return true;
        }

        if (freshRequest.CapturedAtUtc < admitted.CapturedAtUtc)
        {
            return true;
        }

        return freshRequest.ProbeGeneration > 0 && freshRequest.ProbeGeneration <= admitted.InitialProbeGeneration;
    }

    /// <summary>
    /// Old comparative recheck for decisions without a capability-probe snapshot (legacy adapter,
    /// or a caller-constructed decision). The new anchored rules need the initial facts snapshot.
    /// </summary>
    private static MlogBoundaryDecision LegacyRevalidate(
        MlogBoundaryDecision admitted, MlogBoundaryRequest request, long? candidateLastSequence)
    {
        var recheck = EvaluateBeforeFull(request);
        if (recheck.Verdict == MlogBoundaryVerdict.Blocked)
        {
            return recheck;
        }

        if (admitted.Verdict == MlogBoundaryVerdict.ProvenReady)
        {
            if (recheck.Verdict != MlogBoundaryVerdict.ProvenReady ||
                recheck.StartSequence != admitted.StartSequence)
            {
                return Blocked(request, BoundaryChanged,
                    Describe(request) +
                    $"; admitted start={admitted.StartSequence?.ToString() ?? "null"} " +
                    $"recheck verdict={recheck.Verdict} start={recheck.StartSequence?.ToString() ?? "null"}");
            }

            if (candidateLastSequence != admitted.StartSequence)
            {
                return Blocked(request, WatermarkMismatch,
                    Describe(request) +
                    $"; candidate LastSequence={candidateLastSequence?.ToString() ?? "null"} " +
                    $"!= admitted start={admitted.StartSequence?.ToString() ?? "null"}");
            }

            return recheck;
        }

        // admitted FullOnlyIncrementalUnready
        if (recheck.Verdict == MlogBoundaryVerdict.ProvenReady)
        {
            return Blocked(request, BoundaryChanged,
                Describe(request) +
                $"; boundary became provable (start={recheck.StartSequence}) after an unready full admission");
        }

        if (candidateLastSequence is not null)
        {
            return Blocked(request, WatermarkMismatch,
                Describe(request) +
                $"; full-only admission requires LastSequence=null but candidate={candidateLastSequence}");
        }

        return recheck;
    }

    /// <summary>
    /// Revalidates an admitted <see cref="MlogBoundaryVerdict.FullOnlyIncrementalUnready"/> after
    /// the capability/role gates. A boundary that became provable cannot be adopted post hoc, and
    /// the candidate must stay null.
    /// </summary>
    private static MlogBoundaryDecision RevalidateUnready(
        MlogBoundaryRequest freshRequest, long? candidateLastSequence)
    {
        var recheck = EvaluateBeforeFull(freshRequest);
        if (recheck.Verdict == MlogBoundaryVerdict.Blocked)
        {
            return recheck;
        }

        if (recheck.Verdict == MlogBoundaryVerdict.ProvenReady)
        {
            return Blocked(freshRequest, BoundaryChanged,
                Describe(freshRequest) +
                $"; boundary became provable (start={recheck.StartSequence}) after an unready full admission");
        }

        if (candidateLastSequence is not null)
        {
            return Blocked(freshRequest, WatermarkMismatch,
                Describe(freshRequest) +
                $"; full-only admission requires LastSequence=null but candidate={candidateLastSequence}");
        }

        return recheck;
    }

    private static (string Code, string Detail)? CapabilityBlocker(MlogBoundaryRequest request)
    {
        if (!request.HasCapabilityProbe)
        {
            // Legacy adapter without ISourceCapabilityProbe: no capability facts exist. Only the
            // existing trusted checkpoint or the explicit InitialSequence may supply a start.
            return null;
        }

        var facts = request.Facts;
        if (facts is null)
        {
            var code = string.IsNullOrWhiteSpace(request.ProbeFailureCode)
                ? "mlog_probe_failed"
                : request.ProbeFailureCode!;
            return (code, Describe(request) + "; capability probe returned no facts");
        }

        if (facts.FormatVersion != 1 || facts.Mlog.FormatVersion != 1)
        {
            return ("source_capability_format_unsupported",
                Describe(request) + $"; formats={facts.FormatVersion}/{facts.Mlog.FormatVersion}");
        }

        if (string.Equals(facts.BlockerCode, "source_capability_unobserved", StringComparison.Ordinal))
        {
            return ("source_capability_unobserved", Describe(request) + "; capability facts are the conservative Unknown");
        }

        if (facts.TimeBoundary.PermissionDenied ||
            string.Equals(facts.BlockerCode, "permission_denied", StringComparison.Ordinal) ||
            string.Equals(facts.Mlog.BlockerCode, "permission_denied", StringComparison.Ordinal))
        {
            return ("mlog_permission_denied", Describe(request) + "; source capability observation was permission denied");
        }

        var mlog = facts.Mlog;
        if (!mlog.HasSequenceColumn)
        {
            return ("mlog_sequence_column_missing", Describe(request) + "; MLOG has no SEQUENCE$$ column");
        }

        if (!mlog.DedicatedMlog)
        {
            return ("mlog_shared_log_forbidden", Describe(request) + "; MLOG is shared, not dedicated");
        }

        if (!string.IsNullOrWhiteSpace(mlog.BlockerCode) && !IsCleanupOnlyBlocker(mlog.BlockerCode))
        {
            return (mlog.BlockerCode!, Describe(request) + $"; probe MLOG blocker={mlog.BlockerCode}");
        }

        if (mlog.UnclosedSequenceGaps is { Count: > 0 } gaps)
        {
            var first = gaps.OrderBy(gap => gap.FromInclusive).First();
            return ("mlog_unclosed_sequence_gaps",
                Describe(request) + $"; unclosed gaps={gaps.Count} first=({first.FromInclusive},{first.ToInclusive})");
        }

        if (mlog.SafeNonZeroStartSequence is { } safeStart)
        {
            if (safeStart < 0)
            {
                return (StartBoundaryUnproven, Describe(request) + $"; probe safe_start={safeStart} is negative");
            }

            if (mlog.MaxObservedSequence is { } maxObserved && safeStart >= maxObserved)
            {
                return (StartBoundaryUnproven,
                    Describe(request) + $"; probe safe_start={safeStart} is not below max_observed={maxObserved}");
            }
        }

        return null;
    }

    /// <summary>Cleanup-only blockers never forbid an ordered MLOG read (they only forbid purge).</summary>
    private static bool IsCleanupOnlyBlocker(string code) =>
        code is "source_read_only" or "source_not_primary";

    /// <summary>
    /// Converts a would-be block into a full-only (incremental unready) outcome when the operator
    /// explicitly allowed that and there is no trusted positive progress that nulling could discard.
    /// </summary>
    private static MlogBoundaryDecision BlockedOrUnready(MlogBoundaryRequest request, string code, string proof,
        bool resumeContinuation = false)
    {
        var mayDropToFullOnly = request.AllowFullOnlyIncrementalUnready &&
            request.CurrentCheckpoint?.LastSequence is null or 0 &&
            (request.ResumeBoundary is null || resumeContinuation);
        return mayDropToFullOnly ? Unready(request, code, proof) : Blocked(request, code, proof);
    }

    private static MlogBoundaryDecision Ready(MlogBoundaryRequest request, long start,
        MlogBoundaryStartSource source, string proof,
        MlogCoverageObservation admittedObservation = default) => new()
    {
        Verdict = MlogBoundaryVerdict.ProvenReady,
        StartSequence = start,
        Source = source,
        BlockerCode = null,
        CapturedAtUtc = request.CapturedAtUtc,
        CoverageProof = proof,
        InitialFacts = InitialFacts(request),
        InitialRequest = request,
        InitialProbeGeneration = request.ProbeGeneration,
        AdmittedObservedMinSequence = admittedObservation.MinSequence,
        AdmittedObservedMaxSequence = admittedObservation.MaxSequence,
        AdmittedObservedRowCount = admittedObservation.RowCount
    };

    private static MlogBoundaryDecision Blocked(MlogBoundaryRequest request, string code, string proof) => new()
    {
        Verdict = MlogBoundaryVerdict.Blocked,
        StartSequence = null,
        Source = null,
        BlockerCode = code,
        CapturedAtUtc = request.CapturedAtUtc,
        CoverageProof = proof,
        InitialFacts = InitialFacts(request),
        InitialRequest = request,
        InitialProbeGeneration = request.ProbeGeneration
    };

    private static MlogBoundaryDecision Unready(MlogBoundaryRequest request, string code, string proof) => new()
    {
        Verdict = MlogBoundaryVerdict.FullOnlyIncrementalUnready,
        StartSequence = null,
        Source = null,
        BlockerCode = code,
        CapturedAtUtc = request.CapturedAtUtc,
        CoverageProof = proof + "; full-only allowed: incremental not ready, LastSequence must stay null",
        InitialFacts = InitialFacts(request),
        InitialRequest = request,
        InitialProbeGeneration = request.ProbeGeneration
    };

    private static SourceCapabilityFacts? InitialFacts(MlogBoundaryRequest request) =>
        request.HasCapabilityProbe ? request.Facts : null;

    /// <summary>Compact, machine-readable description of the evidence the decision is based on.</summary>
    private static string Describe(MlogBoundaryRequest request)
    {
        var captured = request.CapturedAtUtc.ToString("O");
        if (!request.HasCapabilityProbe)
        {
            return $"captured={captured}; capability_probe=absent (legacy adapter)";
        }

        var facts = request.Facts;
        if (facts is null)
        {
            return $"captured={captured}; capability_probe=present; facts=null; probe_failure={request.ProbeFailureCode ?? "none"}; " +
                   $"probe_generation={request.ProbeGeneration}";
        }

        var mlog = facts.Mlog;
        return $"captured={captured}; capability_probe=present; facts_format={facts.FormatVersion}; " +
               $"has_sequence={mlog.HasSequenceColumn}; dedicated={mlog.DedicatedMlog}; " +
               $"safe_start={mlog.SafeNonZeroStartSequence?.ToString() ?? "null"}; " +
               $"max_observed={mlog.MaxObservedSequence?.ToString() ?? "null"}; " +
               $"min_observed={mlog.MinObservedSequence?.ToString() ?? "null"}; " +
               $"observed_rows={mlog.ObservedRowCount?.ToString() ?? "null"}; " +
               $"range_unavailable={mlog.ObservedRangeUnavailable}; " +
               $"unclosed_gaps={mlog.UnclosedSequenceGaps.Count}; " +
               $"cleanup_allowed={mlog.SourceLogCleanupAllowed}; " +
               $"mlog_blocker={mlog.BlockerCode ?? "none"}; " +
               $"permission_denied={facts.TimeBoundary.PermissionDenied}; " +
               $"role={facts.TimeBoundary.DatabaseRole}; probe_generation={request.ProbeGeneration}; " +
               $"facts_blocker={facts.BlockerCode ?? "none"}";
    }
}
