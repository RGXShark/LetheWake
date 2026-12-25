using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T24 source side: non-zero MLOG start, long transactions and rollback holes are modelled as
/// persisted gap facts. The evaluator never advances to max(observed) across an unresolved hole;
/// a gap is crossable only after an explicit confirmation or when the late commit fills it.
/// </summary>
public sealed class W1EMlogSequenceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = T0.AddMinutes(1);

    [Fact]
    public void T24_NonZeroStart_UsesLowestVisibleSequence_NotZero()
    {
        Assert.Equal(5000, OracleMlogSequenceRules.StartExclusive(5001));
        Assert.Equal(0, OracleMlogSequenceRules.StartExclusive(1));
        Assert.Equal(0, OracleMlogSequenceRules.StartExclusive(0));

        var good = OracleMlogSequenceRules.Evaluate(5000, [5001, 5002, 5003], null, T0);
        Assert.False(good.BlockedByGap);
        Assert.Equal(5003, good.SafeAdvanceExclusive);

        // Starting from a hard-coded 0 on a non-zero log is an unresolved gap, not silently accepted.
        var fromZero = OracleMlogSequenceRules.Evaluate(0, [5001, 5002, 5003], null, T0);
        Assert.True(fromZero.BlockedByGap);
        Assert.Equal(0, fromZero.SafeAdvanceExclusive);
        Assert.Equal(5001, fromZero.PendingGap!.ToExclusive);
    }

    [Fact]
    public void T24_RollbackHole_NeverJumpsToMaxObservedSequence()
    {
        var verdict = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], null, T0);

        Assert.True(verdict.BlockedByGap);
        Assert.Equal(1000, verdict.SafeAdvanceExclusive);
        Assert.Equal(1003, verdict.HighestObserved);
        Assert.True(verdict.SafeAdvanceExclusive < verdict.HighestObserved);
        Assert.Equal("mlog_sequence_gap_pending", verdict.ReasonCode);
        Assert.NotNull(verdict.PendingGap);
        Assert.Equal(1000, verdict.PendingGap!.FromExclusive);
        Assert.Equal(1002, verdict.PendingGap.ToExclusive);
        Assert.Single(verdict.Gaps);
    }

    [Fact]
    public void T24_RollbackHole_PersistedGapIsUpdated_ButStillBlocksWithoutConfirmation()
    {
        var first = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], null, T0);
        var second = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], first.Gaps, T1);

        Assert.True(second.BlockedByGap);
        Assert.Equal(1000, second.SafeAdvanceExclusive);
        var gap = Assert.Single(second.Gaps);
        Assert.Equal(T0, gap.FirstSeenUtc);
        Assert.Equal(T1, gap.LastSeenUtc);
        Assert.Equal(2, gap.SeenCount);
        Assert.False(gap.IsConfirmed);
    }

    [Fact]
    public void T24_ConfirmedGap_IsCrossable_OnlyAfterExplicitConfirmation()
    {
        var first = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], null, T0);
        var confirmed = OracleMlogSequenceRules.ConfirmGap(first.PendingGap!, T1);

        var verdict = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], [confirmed], T1);

        Assert.False(verdict.BlockedByGap);
        Assert.Equal(1003, verdict.SafeAdvanceExclusive);
        Assert.Empty(verdict.Gaps);
    }

    [Fact]
    public void T24_LongTransaction_LateCommitFillsTheHole()
    {
        var blocked = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], null, T0);
        Assert.True(blocked.BlockedByGap);
        Assert.Equal(1000, blocked.SafeAdvanceExclusive);

        // The long transaction commits late: 1001 becomes visible, no gap remains.
        var resolved = OracleMlogSequenceRules.Evaluate(1000, [1001, 1002, 1003], blocked.Gaps, T1);
        Assert.False(resolved.BlockedByGap);
        Assert.Equal(1003, resolved.SafeAdvanceExclusive);
        Assert.Empty(resolved.Gaps);
    }

    [Fact]
    public void T24_EmptyObservation_DoesNotAdvance()
    {
        var verdict = OracleMlogSequenceRules.Evaluate(1000, [], null, T0);
        Assert.False(verdict.BlockedByGap);
        Assert.Equal(1000, verdict.SafeAdvanceExclusive);
        Assert.Equal("mlog_no_visible_change", verdict.ReasonCode);
    }

    [Fact]
    public void T24_ContiguousObservation_AdvancesToMaxObserved()
    {
        var verdict = OracleMlogSequenceRules.Evaluate(1000, [1001, 1002, 1003], null, T0);
        Assert.False(verdict.BlockedByGap);
        Assert.Equal(1003, verdict.SafeAdvanceExclusive);
        Assert.Equal("mlog_sequence_contiguous", verdict.ReasonCode);
    }

    [Fact]
    public void T24_ConfirmedGapMustCoverTheWholeMissingRange()
    {
        var partial = new OracleMlogGapFact { FromExclusive = 1000, ToExclusive = 1001, ConfirmedAtUtc = T0 };
        var verdict = OracleMlogSequenceRules.Evaluate(1000, [1002], [partial], T0);
        Assert.True(verdict.BlockedByGap);
        Assert.Equal(1000, verdict.SafeAdvanceExclusive);
    }

    [Fact]
    public void T24_UnreachedPriorGap_IsRetainedAcrossAShortSample()
    {
        var prior = new OracleMlogGapFact { FromExclusive = 1100, ToExclusive = 1102, SeenCount = 3 };
        var verdict = OracleMlogSequenceRules.Evaluate(1000, [1001, 1002], [prior], T0);

        Assert.False(verdict.BlockedByGap);
        Assert.Equal(1002, verdict.SafeAdvanceExclusive);
        var retained = Assert.Single(verdict.Gaps);
        Assert.Equal(1100, retained.FromExclusive);
        Assert.Equal(1102, retained.ToExclusive);
        Assert.Equal(3, retained.SeenCount);
    }

    [Fact]
    public void T24_ContractGapConversion_IsInclusiveAndRoundTrips()
    {
        var gap = new OracleMlogGapFact { FromExclusive = 1000, ToExclusive = 1002, SeenCount = 2 };

        var inclusive = SourceCapabilityMapping.ToSourceSequenceGap(gap);
        Assert.NotNull(inclusive);
        Assert.Equal(1001, inclusive!.FromInclusive);
        Assert.Equal(1001, inclusive.ToInclusive);

        var back = SourceCapabilityMapping.FromSourceSequenceGap(inclusive);
        Assert.Equal(1000, back.FromExclusive);
        Assert.Equal(1002, back.ToExclusive);

        Assert.Equal(new SourceSequenceGap(1001, 1002),
            SourceCapabilityMapping.ToSourceSequenceGap(new OracleMlogGapFact { FromExclusive = 1000, ToExclusive = 1003 }));
        Assert.Null(SourceCapabilityMapping.ToSourceSequenceGap(new OracleMlogGapFact { FromExclusive = 1000, ToExclusive = 1001 }));
    }

    [Fact]
    public void T24_GapFacts_RoundTripThroughJson_ForPersistence()
    {
        var gap = new OracleMlogGapFact
        {
            FromExclusive = 1000,
            ToExclusive = 1002,
            FirstSeenUtc = T0,
            LastSeenUtc = T1,
            SeenCount = 2
        };

        var json = JsonSerializer.Serialize(gap);
        var back = JsonSerializer.Deserialize<OracleMlogGapFact>(json);

        Assert.Equal(gap, back);
        Assert.Equal(json, JsonSerializer.Serialize(back));
        Assert.False(back!.IsConfirmed);
    }

    [Fact]
    public void T24_AfterCrossingAConfirmedGap_NormalContiguityResumes()
    {
        var confirmed = new OracleMlogGapFact
        {
            FromExclusive = 1000, ToExclusive = 1002, ConfirmedAtUtc = T1, SeenCount = 1
        };
        var skipped = OracleMlogSequenceRules.Evaluate(1000, [1002, 1003], [confirmed], T1);
        Assert.Equal(1003, skipped.SafeAdvanceExclusive);
        Assert.False(skipped.BlockedByGap);

        var next = OracleMlogSequenceRules.Evaluate(skipped.SafeAdvanceExclusive, [1004, 1005], null, T1);
        Assert.False(next.BlockedByGap);
        Assert.Equal(1005, next.SafeAdvanceExclusive);
    }
}