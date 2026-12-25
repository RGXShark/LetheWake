using LetheWake.Contracts;
using LetheWake.Core.Recovery;

namespace LetheWake.Tests;

/// <summary>
/// 06 fix02 (B group): helpers for the commit-time revalidation matrix. Every fact is synthetic;
/// no source database is contacted. Requests are built explicitly so the freshness generation and
/// capture-instant paths are visible in each test.
/// </summary>
internal static class W1Fix02A06
{
    public static readonly DateTimeOffset AdmittedAt = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset FreshAt = AdmittedAt.AddSeconds(30);

    public static MlogBoundaryRequest Request(
        SourceCapabilityFacts facts,
        TableSyncConfig? table = null,
        SyncWatermark? current = null,
        SyncWatermark? resume = null,
        bool allowFullOnly = false,
        int generation = 1,
        DateTimeOffset? capturedAt = null) => new()
    {
        Table = table ?? W1Fix06Facts.MlogTable(),
        CurrentCheckpoint = current,
        ResumeBoundary = resume,
        Facts = facts,
        HasCapabilityProbe = true,
        AllowFullOnlyIncrementalUnready = allowFullOnly,
        CapturedAtUtc = capturedAt ?? AdmittedAt,
        ProbeGeneration = generation
    };

    /// <summary>New request object captured after admission; the probe generation advances 1 -> 2 by default.</summary>
    public static MlogBoundaryRequest Fresh(
        MlogBoundaryRequest request,
        SourceCapabilityFacts? facts = null,
        string? probeFailureCode = null,
        DateTimeOffset? capturedAt = null,
        int? generation = null) => request with
    {
        Facts = facts ?? request.Facts,
        ProbeFailureCode = probeFailureCode,
        CapturedAtUtc = capturedAt ?? FreshAt,
        ProbeGeneration = generation ?? request.ProbeGeneration + 1
    };

    /// <summary>A fresh request whose probe returned no facts (timeout / failure / cancelled).</summary>
    public static MlogBoundaryRequest FailedProbe(
        MlogBoundaryRequest request,
        string? probeFailureCode = null,
        DateTimeOffset? capturedAt = null) => request with
    {
        Facts = null,
        ProbeFailureCode = probeFailureCode,
        CapturedAtUtc = capturedAt ?? FreshAt,
        ProbeGeneration = request.ProbeGeneration + 1
    };

    public static SourceCapabilityFacts WithRole(SourceCapabilityFacts facts, SourceDatabaseRole role) =>
        facts with { TimeBoundary = facts.TimeBoundary with { DatabaseRole = role } };

    /// <summary>
    /// Facts shaped like today's Oracle probe output for a contiguous visible range: observed
    /// bounds only, no proven lower bound (SafeNonZeroStartSequence stays null).
    /// </summary>
    public static SourceCapabilityFacts VisibleRangeOnly(long maxObserved)
    {
        var facts = W1Fix06Facts.KnownSafeStart(9000, maxObserved);
        return facts with { Mlog = facts.Mlog with { SafeNonZeroStartSequence = null } };
    }

    public static void AssertBlocked(MlogBoundaryDecision decision, string code)
    {
        ArgumentNullException.ThrowIfNull(decision);
        Xunit.Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Xunit.Assert.True(decision.IsBlocked);
        Xunit.Assert.Equal(code, decision.BlockerCode);
        Xunit.Assert.Null(decision.StartSequence);
        Xunit.Assert.Null(decision.WatermarkSequence);
        Xunit.Assert.False(decision.IncrementalReady);
        Xunit.Assert.False(decision.MayReadFull);
    }
}