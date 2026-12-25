using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 fix02 (B group): the 12 synthetic-fact commit-time revalidation scenarios. Every admission
/// goes through <see cref="MlogBoundaryAdjudicator.EvaluateBeforeFull"/> and is then revalidated
/// with a NEW request (new timestamp + advanced probe generation) carrying fresh facts. The
/// admitted <c>StartSequence</c> is the anchor in every case; a higher MaxObservedSequence never
/// becomes the watermark. All values are synthetic and offline.
/// </summary>
public sealed class W1Fix02A06RevalidationMatrixTests
{
    private static MlogBoundaryDecision Admit(MlogBoundaryRequest request) =>
        MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

    private static MlogBoundaryDecision Revalidate(
        MlogBoundaryDecision admitted, MlogBoundaryRequest fresh, long? candidate) =>
        MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, candidate);

    private static MlogBoundaryRequest Known() =>
        W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010));

    // 1. Stable: same facts, new capture -> allowed, anchored on 9000.
    [Fact]
    public void Scenario01_StableFacts_RevalidateAllows_AndKeepsAnchor()
    {
        var request = Known();
        var admitted = Admit(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(9000, admitted.StartSequence);

        var rechecked = Revalidate(admitted, W1Fix02A06.Fresh(request), 9000);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(9000, rechecked.StartSequence);
        Assert.Equal(9000, rechecked.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ProbedSafeBoundary, rechecked.Source);
        Assert.Equal(W1Fix02A06.FreshAt, rechecked.CapturedAtUtc);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
    }

    // 2. Only new higher sequences: allowed; the watermark stays the admitted start (never 9050).
    [Fact]
    public void Scenario02_OnlyHigherObservedSequences_RevalidateAllows_AndAnchorsAtAdmittedStart()
    {
        var request = Known();
        var admitted = Admit(request);

        var higher = W1Fix06Facts.KnownSafeStart(9000, 9050);
        var rechecked = Revalidate(admitted, W1Fix02A06.Fresh(request, higher), 9000);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(9000, rechecked.StartSequence);
        Assert.Equal(9000, rechecked.WatermarkSequence);
        Assert.NotEqual(9050, rechecked.WatermarkSequence);
        Assert.Equal(9050, rechecked.InitialFacts!.Mlog.MaxObservedSequence);
        Assert.Contains("fresh max_observed=9050", rechecked.CoverageProof);
    }

    // 3. SEQUENCE$$ capability disappears mid-run -> block with the column code.
    [Fact]
    public void Scenario03_SequenceCapabilityDisappears_RevalidateBlocks_WithColumnMissing()
    {
        var request = Known();
        var admitted = Admit(request);

        var rechecked = Revalidate(admitted, W1Fix02A06.Fresh(request, W1Fix06Facts.MissingSequence()), 9000);

        W1Fix02A06.AssertBlocked(rechecked, "mlog_sequence_column_missing");
    }

    // 4. Permission revoked -> block with mlog_permission_denied.
    [Fact]
    public void Scenario04_PermissionRevoked_RevalidateBlocks_WithPermissionDenied()
    {
        var request = Known();
        var admitted = Admit(request);

        var rechecked = Revalidate(admitted, W1Fix02A06.Fresh(request, W1Fix06Facts.PermissionDenied()), 9000);

        W1Fix02A06.AssertBlocked(rechecked, "mlog_permission_denied");
    }

    // 5. Role switch (Primary -> PhysicalStandby and Primary -> Unknown) -> block role_changed.
    [Fact]
    public void Scenario05_SourceRoleSwitch_RevalidateBlocks_WithRoleChanged()
    {
        var request = Known();
        var admitted = Admit(request);

        var toStandby = W1Fix02A06.WithRole(W1Fix06Facts.KnownSafeStart(9000, 9050),
            SourceDatabaseRole.PhysicalStandby);
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, toStandby), 9000),
            MlogBoundaryAdjudicator.SourceRoleChanged);

        var toUnknown = W1Fix02A06.WithRole(W1Fix06Facts.KnownSafeStart(9000, 9050),
            SourceDatabaseRole.Unknown);
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, toUnknown), 9000),
            MlogBoundaryAdjudicator.SourceRoleChanged);
    }

    // 6. The log was purged past the admitted boundary (fresh safe start > admitted start).
    [Fact]
    public void Scenario06_LogPurgedPastAdmittedBoundary_RevalidateBlocks()
    {
        var request = Known();
        var admitted = Admit(request);

        var purged = W1Fix06Facts.KnownSafeStart(9050, 9060);
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, purged), 9000),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    // 7. Rollback / unclosed sequence hole -> block with mlog_unclosed_sequence_gaps.
    [Fact]
    public void Scenario07_RollbackOrUnclosedGap_RevalidateBlocks()
    {
        var request = Known();
        var admitted = Admit(request);

        var gapped = W1Fix06Facts.WithGaps(new SourceSequenceGap(9001, 9001));
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, gapped), 9000),
            "mlog_unclosed_sequence_gaps");
    }

    // 8. Late-commit prefix on synthetic facts: admitted 1000 (visible 1001..1003), fresh 999.
    [Fact]
    public void Scenario08_LateCommitBelowProbedBoundary_RevalidateBlocks()
    {
        var request = W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(1000, 1003));
        var admitted = Admit(request);
        Assert.Equal(1000, admitted.StartSequence);

        // Sequence 1000 was still an open transaction at admission; before commit it becomes
        // visible, so a recomputed safe start would be 999 - below the admitted boundary.
        var late = W1Fix06Facts.KnownSafeStart(999, 1003);
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, late), 1000),
            MlogBoundaryAdjudicator.LateCommitBelowBoundary);
    }

    // 9. Probe timeout / failure (Facts=null + code): never reuse the old facts, block by code.
    [Fact]
    public void Scenario09_ProbeTimeoutOrFailure_RevalidateBlocks_WithProbeCode()
    {
        var request = Known();
        var admitted = Admit(request);

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.FailedProbe(request, "mlog_probe_timeout"), 9000),
            "mlog_probe_timeout");
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.FailedProbe(request), 9000),
            "mlog_probe_failed");
    }

    // 10. Normal recovery: a resumed full boundary still revalidates with fresh facts.
    [Fact]
    public void Scenario10_NormalRecovery_ResumedBoundary_Revalidates_AndKeepsBoundary()
    {
        var request = W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010),
            resume: W1Fix06Facts.Resume(9000));
        var admitted = Admit(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(9000, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ResumedFullBoundary, admitted.Source);

        var fresh = W1Fix02A06.Fresh(request, W1Fix06Facts.KnownSafeStart(9000, 9050));
        var rechecked = Revalidate(admitted, fresh, 9000);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(9000, rechecked.StartSequence);
        Assert.Equal(9000, rechecked.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ResumedFullBoundary, rechecked.Source);
    }

    // 11. Explicit InitialSequence = 0 is a legitimate zero; missing (null) is not a start.
    [Fact]
    public void Scenario11_ExplicitZero_IsLegitimate_AndMissingStartIsNot()
    {
        var zeroRequest = W1Fix02A06.Request(W1Fix06Facts.EmptyLog(),
            table: W1Fix06Facts.MlogTable(initialSequence: 0));
        var admittedZero = Admit(zeroRequest);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admittedZero.Verdict);
        Assert.Equal(0, admittedZero.StartSequence);
        Assert.Equal(0, admittedZero.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ExplicitInitialSequence, admittedZero.Source);

        var recheckedZero = Revalidate(admittedZero,
            W1Fix02A06.Fresh(zeroRequest, W1Fix06Facts.EmptyLog()), 0);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, recheckedZero.Verdict);
        Assert.Equal(0, recheckedZero.StartSequence);
        Assert.Equal(0, recheckedZero.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ExplicitInitialSequence, recheckedZero.Source);

        // InitialSequence == null is "uninitialised", not zero: an empty log cannot supply a start.
        var missingRequest = W1Fix02A06.Request(W1Fix06Facts.EmptyLog(),
            table: W1Fix06Facts.MlogTable(initialSequence: null));
        var blocked = Admit(missingRequest);
        W1Fix02A06.AssertBlocked(blocked, MlogBoundaryAdjudicator.StartBoundaryUnproven);
        Assert.Null(blocked.WatermarkSequence);
    }

    // 12. Existing trusted progress is kept even though the probe no longer proves a lower bound.
    [Fact]
    public void Scenario12_ExistingTrustedProgress_IsPreserved_WithoutALowerBoundProof()
    {
        var request = W1Fix02A06.Request(W1Fix02A06.VisibleRangeOnly(9010),
            current: W1Fix06Facts.Checkpoint(5000));
        var admitted = Admit(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(5000, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, admitted.Source);

        var fresh = W1Fix02A06.Fresh(request, W1Fix02A06.VisibleRangeOnly(9050));
        var rechecked = Revalidate(admitted, fresh, 5000);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(5000, rechecked.StartSequence);
        Assert.Equal(5000, rechecked.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, rechecked.Source);
        Assert.NotEqual(9050, rechecked.WatermarkSequence);
    }

    // 12b. Existing trusted progress + a PROVEN safe start above it -> still the purge block.
    [Fact]
    public void ExistingTrustedProgress_ProvenSafeStartAboveCheckpoint_RevalidateBlocks()
    {
        var request = W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(4000, 9010),
            current: W1Fix06Facts.Checkpoint(5000));
        var admitted = Admit(request);
        Assert.Equal(5000, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, admitted.Source);

        var purged = W1Fix06Facts.KnownSafeStart(6000, 6010);
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, purged), 5000),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    // The initial (pre-read) purge rule is kept for independently proven facts.
    [Fact]
    public void InitialEvaluation_ProvenSafeStartAboveTrustedCheckpoint_StillBlocks()
    {
        var decision = Admit(W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(5000, 5010),
            current: W1Fix06Facts.Checkpoint(4000)));

        W1Fix02A06.AssertBlocked(decision, "mlog_unclosed_sequence_gaps");
        Assert.Contains("behind the earliest provable log start", decision.CoverageProof);
    }
}