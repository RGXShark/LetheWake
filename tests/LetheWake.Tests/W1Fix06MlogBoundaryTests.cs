using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 / P0-4: full-mode Oracle MLOG boundary adjudication. No zero is fabricated: an unproven
/// start either blocks the run before its first read or (explicit opt-in) leaves LastSequence null.
/// </summary>
public sealed class W1Fix06MlogBoundaryTests
{
    private static MlogBoundaryRequest Request(
        TableSyncConfig? table = null,
        SyncWatermark? current = null,
        SyncWatermark? resume = null,
        SourceCapabilityFacts? facts = null,
        bool hasProbe = true,
        bool allowFullOnly = false,
        string? probeFailureCode = null) => new()
    {
        Table = table ?? W1Fix06Facts.MlogTable(),
        CurrentCheckpoint = current,
        ResumeBoundary = resume,
        Facts = facts,
        HasCapabilityProbe = hasProbe,
        AllowFullOnlyIncrementalUnready = allowFullOnly,
        CapturedAtUtc = W1Fix06Facts.ObservedAt,
        ProbeFailureCode = probeFailureCode
    };

    private static void AssertBlocked(MlogBoundaryDecision decision, string code)
    {
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.True(decision.IsBlocked);
        Assert.Equal(code, decision.BlockerCode);
        Assert.Null(decision.StartSequence);
        Assert.Null(decision.WatermarkSequence);
        Assert.False(decision.IncrementalReady);
        Assert.False(decision.MayReadFull);
    }

    /// <summary>
    /// A freshly built revalidation request (a different object from the admitted one) captured
    /// after the admission. ProbeGeneration is bumped so a same-tick Windows clock does not make
    /// equal timestamps stale (the caller-supplied generation is the primary freshness guard).
    /// </summary>
    private static MlogBoundaryRequest Fresh(MlogBoundaryRequest request, SourceCapabilityFacts? facts = null) =>
        request with
        {
            Facts = facts ?? request.Facts,
            CapturedAtUtc = request.CapturedAtUtc.AddSeconds(1),
            ProbeGeneration = request.ProbeGeneration + 1
        };

    [Fact]
    public void MissingSequence_BlocksBeforeFullRead_AndNeverProducesZero()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: W1Fix06Facts.MissingSequence()));

        AssertBlocked(decision, "mlog_sequence_column_missing");
        Assert.Equal(W1Fix06Facts.ObservedAt, decision.CapturedAtUtc);
        Assert.Contains("has_sequence=False", decision.CoverageProof);
    }

    [Fact]
    public void ProbeSafeNonZeroStart_IsUsedVerbatim_NotZeroOrMaxSequence()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(facts: W1Fix06Facts.KnownSafeStart(9000, 9010)));

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.True(decision.IncrementalReady);
        Assert.True(decision.MayReadFull);
        Assert.False(decision.IsBlocked);
        Assert.Equal(9000, decision.StartSequence);
        Assert.Equal(9000, decision.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ProbedSafeBoundary, decision.Source);
        Assert.Null(decision.BlockerCode);
        Assert.Equal(W1Fix06Facts.ObservedAt, decision.CapturedAtUtc);
        Assert.Contains("safe_start=9000", decision.CoverageProof);
        Assert.Contains("max_observed=9010", decision.CoverageProof);
        Assert.NotEqual(0, decision.StartSequence);
        Assert.NotEqual(9010, decision.StartSequence);
    }

    [Fact]
    public void ExplicitZero_IsALegitimateOperatorStart_WhileNullIsUninitialised()
    {
        var explicitZero = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(table: W1Fix06Facts.MlogTable(initialSequence: 0),
                facts: W1Fix06Facts.KnownSafeStart(9000, 9010)));

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, explicitZero.Verdict);
        Assert.Equal(0, explicitZero.StartSequence);
        Assert.Equal(0, explicitZero.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ExplicitInitialSequence, explicitZero.Source);

        // InitialSequence == null is "uninitialised", not "zero": an empty log cannot supply a start.
        var uninitialised = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(table: W1Fix06Facts.MlogTable(initialSequence: null), facts: W1Fix06Facts.EmptyLog()));
        AssertBlocked(uninitialised, MlogBoundaryAdjudicator.StartBoundaryUnproven);
    }

    [Fact]
    public void UnprovenStart_BlocksByDefault_AndFullOnlyOptInLeavesSequenceNull()
    {
        var blocked = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: W1Fix06Facts.EmptyLog()));
        AssertBlocked(blocked, MlogBoundaryAdjudicator.StartBoundaryUnproven);

        var fullOnly = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(facts: W1Fix06Facts.EmptyLog(), allowFullOnly: true));

        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, fullOnly.Verdict);
        Assert.True(fullOnly.MayReadFull);
        Assert.False(fullOnly.IncrementalReady);
        Assert.False(fullOnly.IsBlocked);
        Assert.Null(fullOnly.StartSequence);
        Assert.Null(fullOnly.WatermarkSequence);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, fullOnly.BlockerCode);
        Assert.Contains("full-only allowed", fullOnly.CoverageProof);
    }

    [Fact]
    public void EmptyLog_CannotProveAStart()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: W1Fix06Facts.EmptyLog()));

        AssertBlocked(decision, MlogBoundaryAdjudicator.StartBoundaryUnproven);
        Assert.Null(decision.StartSequence);
    }

    [Fact]
    public void LateCommitHole_Blocks_UntilItFills()
    {
        var hole = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(facts: W1Fix06Facts.WithGaps(new SourceSequenceGap(9001, 9002))));
        AssertBlocked(hole, "mlog_unclosed_sequence_gaps");

        // The long transaction commits: the hole is filled and the range is provable again.
        var filled = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(facts: W1Fix06Facts.KnownSafeStart(9000, 9010)));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, filled.Verdict);
        Assert.Equal(9000, filled.StartSequence);
    }

    [Fact]
    public void RollbackHole_Blocks_NeverSkipsToMaxSequence()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(facts: W1Fix06Facts.WithGaps(new SourceSequenceGap(9001, 9001))));

        AssertBlocked(decision, "mlog_unclosed_sequence_gaps");
        Assert.NotEqual(9010, decision.WatermarkSequence);
    }

    [Fact]
    public void PermissionDenied_Blocks()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: W1Fix06Facts.PermissionDenied()));

        AssertBlocked(decision, "mlog_permission_denied");
    }

    [Fact]
    public void ReadOnlyStandby_CleanupOnlyBlocker_DoesNotBlockProvenOrderedRead()
    {
        var facts = W1Fix06Facts.ReadOnlyStandby();
        Assert.False(facts.Mlog.SourceLogCleanupAllowed);

        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: facts));

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.Equal(9000, decision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ProbedSafeBoundary, decision.Source);
    }

    [Fact]
    public void SharedMlog_Blocks()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: W1Fix06Facts.SharedMlog()));

        AssertBlocked(decision, "mlog_shared_log_forbidden");
    }

    [Fact]
    public void ExistingTrustedProgress_IsNeverRegressed_AndIsNotReplacedByProbeStart()
    {
        // current 5000 > probe safe start 4000: keep the trusted checkpoint, never go backwards
        // and never jump forward to the probe value either.
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(current: W1Fix06Facts.Checkpoint(5000), facts: W1Fix06Facts.KnownSafeStart(4000, 9010)));

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.Equal(5000, decision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, decision.Source);
        Assert.Contains("trusted checkpoint last_sequence=5000", decision.CoverageProof);
    }

    [Fact]
    public void OldZeroCheckpoint_IsNotProof()
    {
        // A stored zero with an unproven boundary is not accepted: without a probe-proven start it
        // blocks rather than repeating zero.
        var blocked = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(current: W1Fix06Facts.Checkpoint(0), facts: W1Fix06Facts.EmptyLog()));
        AssertBlocked(blocked, MlogBoundaryAdjudicator.StartBoundaryUnproven);

        // ... but an explicit InitialSequence == 0 makes the stored zero legitimate.
        var explicitZero = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(table: W1Fix06Facts.MlogTable(initialSequence: 0),
                current: W1Fix06Facts.Checkpoint(0),
                facts: W1Fix06Facts.EmptyLog()));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, explicitZero.Verdict);
        Assert.Equal(0, explicitZero.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExplicitInitialSequence, explicitZero.Source);

        // A never-proven legacy zero is replaced by the probe's safe start (never kept as 0).
        var proven = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(current: W1Fix06Facts.Checkpoint(0), facts: W1Fix06Facts.KnownSafeStart(9000, 9010)));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, proven.Verdict);
        Assert.Equal(9000, proven.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ProbedSafeBoundary, proven.Source);
    }

    [Fact]
    public void CheckpointBehindEarliestProvableLogPosition_Blocks()
    {
        // The log was purged / a large missing range is ahead of the trusted checkpoint: continuing
        // from the old value would skip it and jumping to the probe start would too. Block.
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(current: W1Fix06Facts.Checkpoint(5000), facts: W1Fix06Facts.KnownSafeStart(9000, 9010)));

        AssertBlocked(decision, "mlog_unclosed_sequence_gaps");
        Assert.Contains("behind the earliest provable log start", decision.CoverageProof);
    }

    [Fact]
    public void ResumedBoundary_IsReusedAcrossInterruptedInitialization()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(resume: W1Fix06Facts.Resume(9000), facts: W1Fix06Facts.KnownSafeStart(9000, 9010)));

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.Equal(9000, decision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ResumedFullBoundary, decision.Source);
        Assert.Contains("resume boundary last_sequence=9000", decision.CoverageProof);
    }

    [Fact]
    public void ResumedBoundary_StillNeedsCapabilityFacts_AndCannotRegress()
    {
        AssertBlocked(
            MlogBoundaryAdjudicator.EvaluateBeforeFull(
                Request(resume: W1Fix06Facts.Resume(9000), facts: W1Fix06Facts.MissingSequence())),
            "mlog_sequence_column_missing");

        AssertBlocked(
            MlogBoundaryAdjudicator.EvaluateBeforeFull(
                Request(current: W1Fix06Facts.Checkpoint(9500), resume: W1Fix06Facts.Resume(9000),
                    facts: W1Fix06Facts.KnownSafeStart(9000, 9010))),
            "mlog_boundary_regression");

        // A resumed zero boundary still needs the explicit operator zero as proof.
        AssertBlocked(
            MlogBoundaryAdjudicator.EvaluateBeforeFull(
                Request(resume: W1Fix06Facts.Resume(0), facts: W1Fix06Facts.KnownSafeStart(9000, 9010))),
            MlogBoundaryAdjudicator.StartBoundaryUnproven);
    }

    [Fact]
    public void ResumedFullOnlyBoundary_ContinuesWhenFullOnlyIsStillAllowed()
    {
        var request = Request(resume: W1Fix06Facts.Resume(null), facts: W1Fix06Facts.EmptyLog(), allowFullOnly: true);
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, decision.Verdict);
        Assert.Null(decision.StartSequence);
        Assert.Null(decision.WatermarkSequence);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, decision.BlockerCode);

        var notAllowed = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            request with { AllowFullOnlyIncrementalUnready = false });
        AssertBlocked(notAllowed, MlogBoundaryAdjudicator.StartBoundaryUnproven);
    }

    [Fact]
    public void LegacyAdapter_WithoutProbe_OnlyAcceptsTrustedCheckpointOrExplicitInitial()
    {
        var checkpoint = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(hasProbe: false, current: W1Fix06Facts.Checkpoint(5000)));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, checkpoint.Verdict);
        Assert.Equal(5000, checkpoint.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.LegacyUnprobedAdapter, checkpoint.Source);

        var explicitZero = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(hasProbe: false, table: W1Fix06Facts.MlogTable(initialSequence: 0)));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, explicitZero.Verdict);
        Assert.Equal(0, explicitZero.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.LegacyUnprobedAdapter, explicitZero.Source);

        // The old unconditional zero fallback is gone: no checkpoint and no explicit initial block.
        var unproven = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(hasProbe: false));
        AssertBlocked(unproven, MlogBoundaryAdjudicator.StartBoundaryUnproven);
    }

    [Fact]
    public void ProbeFailure_BlocksWithMachineCode()
    {
        AssertBlocked(
            MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: null)),
            "mlog_probe_failed");

        AssertBlocked(
            MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: null, probeFailureCode: "mlog_probe_timeout")),
            "mlog_probe_timeout");
    }

    [Fact]
    public void UnsupportedCapabilityFormat_Blocks()
    {
        var facts = W1Fix06Facts.KnownSafeStart() with { FormatVersion = 2 };
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts: facts)),
            "source_capability_format_unsupported");
    }

    [Fact]
    public void RevalidateBeforeCommit_AcceptsOnlyTheAdmittedSequence()
    {
        var request = Request(facts: W1Fix06Facts.KnownSafeStart(9000, 9010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(9000, admitted.StartSequence);

        // Revalidation must use NEW evidence: a rebuilt request captured after the admission.
        var fresh = Fresh(request);
        var ok = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, 9000);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, ok.Verdict);
        Assert.Equal(9000, ok.StartSequence);
        Assert.Equal(9000, ok.WatermarkSequence);

        // A candidate 0 (the old zero fallback) is a mismatch, never silently accepted.
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, 0),
            "mlog_watermark_mismatch");
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, null),
            "mlog_watermark_mismatch");
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, 9010),
            "mlog_watermark_mismatch");
    }

    [Fact]
    public void RevalidateBeforeCommit_BlocksWhenFactsChangeOrDisappear()
    {
        var request = Request(facts: W1Fix06Facts.KnownSafeStart(9000, 9010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        var missing = Fresh(request, W1Fix06Facts.MissingSequence());
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, missing, 9000),
            "mlog_sequence_column_missing");

        var gapped = Fresh(request, W1Fix06Facts.WithGaps(new SourceSequenceGap(9001, 9001)));
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, gapped, 9000),
            "mlog_unclosed_sequence_gaps");

        // A lower safe start after a probe-proven admission is the late-commit prefix
        // counterexample: a lower sequence became visible after the boundary was admitted.
        var lower = Fresh(request, W1Fix06Facts.KnownSafeStart(8000, 9010));
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, lower, 9000),
            MlogBoundaryAdjudicator.LateCommitBelowBoundary);
    }

    [Fact]
    public void RevalidateBeforeCommit_FullOnlyRequiresNullCandidate()
    {
        var request = Request(facts: W1Fix06Facts.EmptyLog(), allowFullOnly: true);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, admitted.Verdict);
        Assert.Null(admitted.WatermarkSequence);

        var fresh = Fresh(request);
        var ok = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, null);
        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, ok.Verdict);
        Assert.Null(ok.WatermarkSequence);

        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, 0),
            "mlog_watermark_mismatch");

        // The boundary became provable after the unready admission: refuse a post-hoc start.
        var becameReady = Fresh(request, W1Fix06Facts.KnownSafeStart(9000, 9010));
        AssertBlocked(MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, becameReady, null),
            "mlog_boundary_changed");
    }

    [Fact]
    public void FullOnlyOptIn_CannotDiscardExistingPositiveProgress()
    {
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(current: W1Fix06Facts.Checkpoint(5000), facts: W1Fix06Facts.MissingSequence(),
                allowFullOnly: true));

        AssertBlocked(decision, "mlog_sequence_column_missing");
    }

    [Fact]
    public void UpdateTimeStrategy_IsNotApplicable()
    {
        var table = W1Fix06Facts.MlogTable() with { IncrementalStrategy = IncrementalStrategy.UpdateTime };
        Assert.False(MlogBoundaryAdjudicator.AppliesTo(table));

        var request = Request(table: table);
        Assert.Throws<ArgumentException>(() => MlogBoundaryAdjudicator.EvaluateBeforeFull(request));
    }

    [Fact]
    public void AdjudicateFullStart_IsTheSameContractAsEvaluateBeforeFull()
    {
        var request = Request(facts: W1Fix06Facts.KnownSafeStart(9000, 9010));
        Assert.Equal(MlogBoundaryAdjudicator.EvaluateBeforeFull(request),
            MlogBoundaryAdjudicator.AdjudicateFullStart(request));
    }

    [Fact]
    public void HealthyTimestampAndMlogIncrementalDecisions_AreUnchanged()
    {
        // Regression guard: normal timestamp boundary and valid ordered MLOG incremental advance
        // keep working; the new adjudicator only governs the full-mode start admission.
        var now = W1Fix06Facts.ObservedAt;
        var time = SourceCapabilityWatermark.DecideTime(new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = now.AddMinutes(1)
        }, now.AddHours(-1), now.AddMinutes(-5), now);
        Assert.Equal(SourceWatermarkAction.Advance, time.Action);
        Assert.Equal(now.AddMinutes(-5), time.NextWatermark);

        var mlog = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = 5000,
            MaxObservedSequence = 5004,
            SourceLogCleanupAllowed = true
        }, 5000, 5004, now);
        Assert.Equal(SourceWatermarkAction.Advance, mlog.Action);
        Assert.Equal(5004, mlog.NextSequence);

        var mysqlMarker = SourceCapabilityFacts.Unknown with { BlockerCode = "mysql_capability_facts_unavailable" };
        Assert.Equal("mysql_capability_facts_unavailable", mysqlMarker.BlockerCode);
    }
}
