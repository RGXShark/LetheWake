using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 fix02 (B group): order and edge rules of commit-time revalidation. New-fact capability
/// validity is checked first, then role switch, then the anchored boundary rules, then the
/// candidate watermark. Full-only admissions must stay null and cannot adopt a boundary post hoc.
/// </summary>
public sealed class W1Fix02A06RevalidationOrderTests
{
    private static MlogBoundaryRequest Known() =>
        W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010));

    private static MlogBoundaryDecision Revalidate(
        MlogBoundaryDecision admitted, MlogBoundaryRequest fresh, long? candidate) =>
        MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, fresh, candidate);

    [Fact]
    public void CapabilityValidityIsCheckedBeforeRoleSwitch()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var bad = W1Fix02A06.WithRole(W1Fix06Facts.MissingSequence(), SourceDatabaseRole.Unknown);

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, bad), 9000),
            "mlog_sequence_column_missing");
    }

    [Fact]
    public void CapabilityValidityIsCheckedBeforeCandidateMismatch()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var missing = W1Fix06Facts.MissingSequence();

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, missing), 12345),
            "mlog_sequence_column_missing");
    }

    [Fact]
    public void RoleSwitchIsCheckedBeforeBoundaryDrift()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var roleAndDrift = W1Fix02A06.WithRole(
            W1Fix06Facts.KnownSafeStart(8000, 9050), SourceDatabaseRole.PhysicalStandby);

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, roleAndDrift), 9000),
            MlogBoundaryAdjudicator.SourceRoleChanged);
    }

    [Fact]
    public void FreshRequestWithoutProbe_AfterProbeAdmission_IsBlockedAsBoundaryChanged()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var noProbe = W1Fix02A06.Fresh(request) with { HasCapabilityProbe = false };

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, noProbe, 9000),
            MlogBoundaryAdjudicator.BoundaryChanged);
    }

    [Fact]
    public void ProbedBoundaryLosingItsSafeStartProof_IsBlockedAsBoundaryChanged()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        // Fresh facts are otherwise healthy (column present, dedicated, no gaps) but no longer
        // prove a safe start: the probed boundary can no longer be substantiated.
        var noProof = W1Fix02A06.VisibleRangeOnly(9050);
        Assert.Null(noProof.Mlog.SafeNonZeroStartSequence);

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, noProof), 9000),
            MlogBoundaryAdjudicator.BoundaryChanged);
    }

    [Fact]
    public void TrustedCheckpointAboveAdmittedAnchor_IsBlockedAsRegression()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var fresh = W1Fix02A06.Fresh(request) with { CurrentCheckpoint = W1Fix06Facts.Checkpoint(9500) };

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, fresh, 9000),
            MlogBoundaryAdjudicator.BoundaryRegression);
    }

    [Fact]
    public void HigherMaxDoesNotAuthorizeTheNewMaxAsCandidateWatermark()
    {
        var request = Known();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var higher = W1Fix06Facts.KnownSafeStart(9000, 9050);

        // Facts are healthy, but the candidate 9050 (the new maximum) is not the admitted anchor.
        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request, higher), 9050),
            "mlog_watermark_mismatch");

        // The same higher facts with the admitted anchor succeed and stay anchored at 9000.
        var anchored = Revalidate(admitted, W1Fix02A06.Fresh(request, higher), 9000);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, anchored.Verdict);
        Assert.Equal(9000, anchored.WatermarkSequence);
    }

    [Fact]
    public void FullOnlyAdmission_RequiresNullCandidate_AndRejectsPostHocBoundary()
    {
        var request = W1Fix02A06.Request(W1Fix06Facts.EmptyLog(), allowFullOnly: true);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, admitted.Verdict);
        Assert.Null(admitted.WatermarkSequence);

        var ok = Revalidate(admitted, W1Fix02A06.Fresh(request), null);
        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, ok.Verdict);
        Assert.Null(ok.WatermarkSequence);

        W1Fix02A06.AssertBlocked(
            Revalidate(admitted, W1Fix02A06.Fresh(request), 0),
            "mlog_watermark_mismatch");

        // Boundary became provable after the unready admission: refuse a post-hoc start.
        var becameReady = W1Fix02A06.Fresh(request, W1Fix06Facts.KnownSafeStart(9000, 9010));
        W1Fix02A06.AssertBlocked(Revalidate(admitted, becameReady, null),
            MlogBoundaryAdjudicator.BoundaryChanged);
    }
}