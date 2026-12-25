using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 fix02 (B group): the late-commit prefix counterexample from the independent review. Visible
/// 1001..1003 with contiguous COUNT=3 is NOT a lower-bound proof: sequence 1000 may still be in an
/// open transaction and commit only after the full scan. The probe / mapping therefore never
/// derive SafeNonZeroStartSequence = MIN-1 (1000); after 1000 commits the new range 1000..1003
/// still proves nothing (MIN-1 would be 999). All data is synthetic; no Oracle is contacted.
/// </summary>
public sealed class W1Fix02A06LateCommitPrefixTests
{
    private static readonly TableSyncConfig Table = W1EFixtures.OracleMlogTable();

    [Fact]
    public async Task Visible1001To1003_Then1000CommitsAfterFullScan_NeverADerivedSafeStart()
    {
        var beforeQuery = W1EFixtures.UnitOracleQuery(
            minimumSequence: 1001, maximumSequence: 1003, rowCount: 3);
        var capabilityBefore = await OracleSourceCapabilityProbe.ProbeAsync(
            beforeQuery, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Equal(1001, capabilityBefore.Mlog.MinimumSequence);
        Assert.Equal(1003, capabilityBefore.Mlog.MaximumSequence);
        Assert.Equal(3, capabilityBefore.Mlog.RowCount);
        Assert.Contains(SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven, capabilityBefore.Unknowns);
        Assert.DoesNotContain("mlog_visible_sequence_range_incomplete", capabilityBefore.Unknowns);

        var factsBefore = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            beforeQuery, Table, CancellationToken.None);
        Assert.Null(factsBefore.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1003, factsBefore.Mlog.MaxObservedSequence);
        Assert.Empty(factsBefore.Mlog.UnclosedSequenceGaps);
        Assert.True(factsBefore.Mlog.SourceLogCleanupAllowed);
        Assert.Null(factsBefore.Mlog.BlockerCode);
        Assert.Null(factsBefore.BlockerCode);

        var blockedBefore = MlogBoundaryAdjudicator.EvaluateBeforeFull(new MlogBoundaryRequest
        {
            Table = Table,
            Facts = factsBefore,
            HasCapabilityProbe = true,
            CapturedAtUtc = W1Fix02A06.AdmittedAt
        });
        W1Fix02A06.AssertBlocked(blockedBefore, MlogBoundaryAdjudicator.StartBoundaryUnproven);

        // The long transaction commits 1000 AFTER the full scan: the now visible range is the
        // contiguous 1000..1003 (COUNT=4) and the hypothetical MIN-1 would be 999 - still only an
        // observation, never a proven start.
        var afterQuery = W1EFixtures.UnitOracleQuery(
            minimumSequence: 1000, maximumSequence: 1003, rowCount: 4);
        var capabilityAfter = await OracleSourceCapabilityProbe.ProbeAsync(
            afterQuery, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Equal(1000, capabilityAfter.Mlog.MinimumSequence);
        Assert.Contains(SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven, capabilityAfter.Unknowns);

        var factsAfter = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            afterQuery, Table, CancellationToken.None);
        Assert.Null(factsAfter.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1003, factsAfter.Mlog.MaxObservedSequence);
        Assert.Empty(factsAfter.Mlog.UnclosedSequenceGaps);
        Assert.Null(factsAfter.Mlog.BlockerCode);

        var blockedAfter = MlogBoundaryAdjudicator.EvaluateBeforeFull(new MlogBoundaryRequest
        {
            Table = Table,
            Facts = factsAfter,
            HasCapabilityProbe = true,
            CapturedAtUtc = W1Fix02A06.FreshAt
        });
        W1Fix02A06.AssertBlocked(blockedAfter, MlogBoundaryAdjudicator.StartBoundaryUnproven);

        Assert.NotEqual(1000, factsBefore.Mlog.SafeNonZeroStartSequence);
        Assert.NotEqual(999, factsAfter.Mlog.SafeNonZeroStartSequence);
    }

    [Fact]
    public async Task ContiguousRange_ReadTwice_IsStillNotALowerBoundProof()
    {
        // "Two equal readings" (before and after the scan) do not prove the prefix either.
        var first = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            W1EFixtures.UnitOracleQuery(), Table, CancellationToken.None);
        var second = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            W1EFixtures.UnitOracleQuery(), Table, CancellationToken.None);

        Assert.Null(first.Mlog.SafeNonZeroStartSequence);
        Assert.Null(second.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(first.Mlog.MaxObservedSequence, second.Mlog.MaxObservedSequence);
        Assert.Equal(1003, second.Mlog.MaxObservedSequence);

        var blocked = MlogBoundaryAdjudicator.EvaluateBeforeFull(new MlogBoundaryRequest
        {
            Table = Table,
            Facts = second,
            HasCapabilityProbe = true,
            CapturedAtUtc = W1Fix02A06.AdmittedAt
        });
        W1Fix02A06.AssertBlocked(blocked, MlogBoundaryAdjudicator.StartBoundaryUnproven);
    }

    [Fact]
    public async Task ToMlogSequenceFacts_ContiguousRange_KeepsObservation_ButNeverASafeStart()
    {
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            W1EFixtures.UnitOracleQuery(), "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName,
            CancellationToken.None);

        var facts = SourceCapabilityMapping.ToMlogSequenceFacts(capability, Table);

        Assert.True(facts.HasSequenceColumn);
        Assert.True(facts.DedicatedMlog);
        Assert.Null(facts.SafeNonZeroStartSequence);
        Assert.Equal(1003, facts.MaxObservedSequence);
        Assert.Empty(facts.UnclosedSequenceGaps);
        Assert.True(facts.SourceLogCleanupAllowed);
        Assert.Null(facts.BlockerCode);
        Assert.Equal(1, facts.FormatVersion);
    }

    [Fact]
    public async Task ToMlogSequenceFacts_IncompleteRange_StillReportsUnclosedGapBlocker()
    {
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            W1EFixtures.UnitOracleQuery(minimumSequence: 1001, maximumSequence: 1004, rowCount: 3),
            "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);

        var facts = SourceCapabilityMapping.ToMlogSequenceFacts(capability, Table);

        Assert.Null(facts.SafeNonZeroStartSequence);
        Assert.Equal("mlog_unclosed_sequence_gaps", facts.BlockerCode);
        Assert.Equal(1004, facts.MaxObservedSequence);
        Assert.Contains("mlog_visible_sequence_range_incomplete", capability.Unknowns);
    }
}