using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 fix02 (B group): fresh-evidence guards for commit-time revalidation (lead ruling). Reusing
/// the frozen pre-scan request object, backwards capture time or a non-advancing positive probe
/// generation is rejected with mlog_revalidation_not_fresh. A newly built request may carry the
/// same DateTimeOffset tick on Windows (fast in-memory tests) as long as the generation advanced.
/// </summary>
public sealed class W1Fix02A06FreshnessTests
{
    private static MlogBoundaryRequest StableRequest() =>
        W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010));

    [Fact]
    public void SameRequestInstanceResubmitted_IsRejected_AsNotFresh()
    {
        var request = StableRequest();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        // The review counterexample: the pre-scan mlogBoundaryRequest passed back verbatim.
        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, request, 9000);

        W1Fix02A06.AssertBlocked(rechecked, MlogBoundaryAdjudicator.RevalidationNotFresh);
        Assert.Contains("is not newer evidence", rechecked.CoverageProof);
    }

    [Fact]
    public void NewObjectWithSameTimestampAndAdvancedGeneration_IsAccepted_SameTickWindowsClock()
    {
        var request = StableRequest();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        // Simulates two UtcNow reads in the same Windows clock tick: equal instant, but a brand-new
        // request object with an advanced probe generation (05: generation 2 after 1).
        var sameTickNewObject = request with { ProbeGeneration = request.ProbeGeneration + 1 };
        Assert.NotSame(request, sameTickNewObject);

        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, sameTickNewObject, 9000);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(9000, rechecked.StartSequence);
        Assert.Equal(9000, rechecked.WatermarkSequence);
    }

    [Fact]
    public void NewObjectWithSameTimestampAndNoGenerationSupplied_IsAccepted()
    {
        // Both requests use the default ProbeGeneration=0 (caller does not use generations).
        // A same-tick time is tolerated for a new object; the same instance remains rejected.
        var request = W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010), generation: 0);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var sameTick = request with { CapturedAtUtc = request.CapturedAtUtc };
        Assert.NotSame(request, sameTick);

        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, sameTick, 9000);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(9000, rechecked.WatermarkSequence);

        W1Fix02A06.AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, request, 9000),
            MlogBoundaryAdjudicator.RevalidationNotFresh);
    }

    [Fact]
    public void CapturedAtEarlierThanAdmission_IsRejected_AsNotFresh()
    {
        var request = StableRequest();
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var earlier = request with
        {
            CapturedAtUtc = W1Fix02A06.AdmittedAt.AddSeconds(-1),
            ProbeGeneration = request.ProbeGeneration + 1
        };

        W1Fix02A06.AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, earlier, 9000),
            MlogBoundaryAdjudicator.RevalidationNotFresh);
    }

    [Fact]
    public void PositiveGenerationNotAdvanced_IsRejected_AsNotFresh()
    {
        var request = W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010), generation: 2);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(2, admitted.InitialProbeGeneration);

        var sameGeneration = W1Fix02A06.Fresh(request, capturedAt: W1Fix02A06.FreshAt, generation: 2);
        W1Fix02A06.AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, sameGeneration, 9000),
            MlogBoundaryAdjudicator.RevalidationNotFresh);

        var olderGeneration = W1Fix02A06.Fresh(request, capturedAt: W1Fix02A06.FreshAt, generation: 1);
        W1Fix02A06.AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, olderGeneration, 9000),
            MlogBoundaryAdjudicator.RevalidationNotFresh);

        var advanced = W1Fix02A06.Fresh(request, capturedAt: W1Fix02A06.FreshAt, generation: 3);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady,
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, advanced, 9000).Verdict);
    }

    [Fact]
    public void LegacyProbeLessDecision_KeepsOldComparativeRecheck_WithoutFreshnessRule()
    {
        var request = new MlogBoundaryRequest
        {
            Table = W1Fix06Facts.MlogTable(initialSequence: 5000),
            HasCapabilityProbe = false,
            CapturedAtUtc = W1Fix02A06.AdmittedAt
        };
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(5000, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.LegacyUnprobedAdapter, admitted.Source);
        Assert.Null(admitted.InitialFacts);

        // No probe facts exist to be stale: the legacy comparative recheck still applies, and the
        // candidate check still rejects a different value.
        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, request, 5000);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(5000, rechecked.StartSequence);

        W1Fix02A06.AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, request, 5001),
            "mlog_watermark_mismatch");
    }
}