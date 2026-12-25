using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 / P0-4 (fix02): the Oracle capability probe reports only observed sequence bounds. A
/// contiguous visible MIN/MAX/COUNT range is NOT a proof that no lower sequence is still
/// uncommitted (late-commit prefix), so the mapping never derives SafeNonZeroStartSequence = MIN-1.
/// Empty logs, holes (rollback / late commit / purge), shared logs, permission errors and read-only
/// DG are distinguished; MAX(SEQUENCE$$) is never a start.
/// </summary>
public sealed class W1Fix06ProbeTests
{
    private static MlogBoundaryDecision Evaluate(SourceCapabilityFacts facts, SyncWatermark? current = null,
        TableSyncConfig? table = null) => MlogBoundaryAdjudicator.EvaluateBeforeFull(new MlogBoundaryRequest
    {
        Table = table ?? W1EFixtures.OracleMlogTable(),
        CurrentCheckpoint = current,
        Facts = facts,
        HasCapabilityProbe = true,
        CapturedAtUtc = W1Fix06Facts.ObservedAt
    });

    private static async Task<SourceCapabilityFacts> ProbeAsync(IOracleCapabilityQuery query,
        TableSyncConfig? table = null) =>
        await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(query, table ?? W1EFixtures.OracleMlogTable(),
            CancellationToken.None);

    [Fact]
    public async Task Probe_ContiguousRange_DerivesLowestVisibleMinusOne_NotMaxOrZero()
    {
        var query = W1EFixtures.UnitOracleQuery();
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Contains(SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven, capability.Unknowns);

        var facts = await ProbeAsync(query);

        Assert.True(facts.Mlog.HasSequenceColumn);
        Assert.True(facts.Mlog.DedicatedMlog);
        // MIN=1001, MAX=1003, COUNT=3 is contiguous, but a lower sequence may still be an
        // uncommitted open transaction: no safe start is derived (neither MIN-1 nor MAX).
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1003, facts.Mlog.MaxObservedSequence);
        Assert.Empty(facts.Mlog.UnclosedSequenceGaps);
        Assert.True(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Null(facts.Mlog.BlockerCode);

        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, decision.BlockerCode);
        Assert.Null(decision.StartSequence);
        Assert.Null(decision.WatermarkSequence);
        Assert.NotEqual(0, decision.WatermarkSequence);
        Assert.NotEqual(1003, decision.StartSequence);
    }

    [Fact]
    public async Task Probe_NonZeroStart_UsesLowestVisibleMinusOne()
    {
        var facts = await ProbeAsync(W1EFixtures.UnitOracleQuery(
            minimumSequence: 5001, maximumSequence: 5010, rowCount: 10));

        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(5010, facts.Mlog.MaxObservedSequence);
        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, decision.BlockerCode);
        Assert.Null(decision.StartSequence);
        Assert.NotEqual(5000, decision.WatermarkSequence);
        Assert.NotEqual(5010, decision.WatermarkSequence);
    }

    [Fact]
    public async Task Probe_EmptyLog_ReportsNoStart_AndAdjudicatorBlocks()
    {
        var query = new BoundsQuery(
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { null, null, 0L } }),
            W1EFixtures.UnitOracleQuery());

        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Contains("mlog_sequence_range_empty", capability.Unknowns);

        var facts = await ProbeAsync(query);
        Assert.True(facts.Mlog.HasSequenceColumn);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Null(facts.Mlog.MaxObservedSequence);
        Assert.Null(facts.Mlog.BlockerCode);

        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, decision.BlockerCode);
    }

    [Fact]
    public async Task Probe_IncompleteVisibleRange_BlocksAsUnclosedGap_ThenLateCommitFillsIt()
    {
        // Visible sequences 1001, 1003, 1004 (count 3 != range 4): 1002 is a still-open earlier
        // transaction (late commit) or a rollback hole. No start may be derived.
        var holeQuery = new BoundsQuery(
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 1001L, 1004L, 3L } }),
            W1EFixtures.UnitOracleQuery());

        var holeCapability = await OracleSourceCapabilityProbe.ProbeAsync(
            holeQuery, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Contains("mlog_visible_sequence_range_incomplete", holeCapability.Unknowns);

        var holeFacts = await ProbeAsync(holeQuery);
        Assert.Null(holeFacts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal("mlog_unclosed_sequence_gaps", holeFacts.Mlog.BlockerCode);

        var blocked = Evaluate(holeFacts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, blocked.Verdict);
        Assert.Equal("mlog_unclosed_sequence_gaps", blocked.BlockerCode);

        // The long transaction commits: 1002 becomes visible (count == range == 4) and the
        // hole blocker is gone. The visible range is still only an observation, though: no safe
        // start is proven (MIN-1=1000, MAX=1004 and 0 are all refused).
        var filledQuery = new BoundsQuery(
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 1001L, 1004L, 4L } }),
            W1EFixtures.UnitOracleQuery());
        var filledFacts = await ProbeAsync(filledQuery);
        Assert.Null(filledFacts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1004, filledFacts.Mlog.MaxObservedSequence);
        Assert.Empty(filledFacts.Mlog.UnclosedSequenceGaps);
        var filledCapability = await OracleSourceCapabilityProbe.ProbeAsync(
            filledQuery, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Contains(SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven, filledCapability.Unknowns);
        var blockedAfterFill = Evaluate(filledFacts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, blockedAfterFill.Verdict);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, blockedAfterFill.BlockerCode);
        Assert.Null(blockedAfterFill.StartSequence);
    }

    [Fact]
    public async Task Probe_PermissionDenied_Blocks_NotUnprovenZero()
    {
        var facts = await ProbeAsync(W1EFixtures.UnitOracleQuery(roleError: 942));

        Assert.True(facts.TimeBoundary.PermissionDenied);
        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal("mlog_permission_denied", decision.BlockerCode);
        Assert.Null(decision.WatermarkSequence);
    }

    [Fact]
    public async Task Probe_BoundsPermissionDenied_Blocks()
    {
        var query = new BoundsQuery(
            () => OracleCapabilityQueryResult.Error(942, "ORA-00942: table or view does not exist"),
            W1EFixtures.UnitOracleQuery());
        var facts = await ProbeAsync(query);

        Assert.True(facts.TimeBoundary.PermissionDenied);
        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal("mlog_permission_denied", decision.BlockerCode);
    }

    [Fact]
    public async Task Probe_MissingSequenceColumn_BlocksWithColumnMissing()
    {
        var facts = await ProbeAsync(W1EFixtures.UnitOracleQuery(sequenceEnabled: false, withSequenceColumn: false));

        Assert.False(facts.Mlog.HasSequenceColumn);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);

        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal("mlog_sequence_column_missing", decision.BlockerCode);
    }

    [Fact]
    public async Task Probe_SharedMlog_Blocks_AndNeverAllowsCleanup()
    {
        var table = W1EFixtures.OracleMlogTable(dedicated: false);
        var facts = await ProbeAsync(W1EFixtures.UnitOracleQuery(), table);

        Assert.False(facts.Mlog.DedicatedMlog);
        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);

        var decision = Evaluate(facts, table: table);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal("mlog_shared_log_forbidden", decision.BlockerCode);
    }

    [Fact]
    public async Task Probe_ReadOnlyStandby_CleanupBlocked_ButProvenOrderedReadAllowed()
    {
        var facts = await ProbeAsync(W1EFixtures.UnitOracleQuery(
            role: "PHYSICAL STANDBY", openMode: "READ ONLY WITH APPLY", lagValue: "+00 00:05:00"));

        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Equal("source_read_only", facts.Mlog.BlockerCode);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1003, facts.Mlog.MaxObservedSequence);

        var decision = Evaluate(facts);
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.Equal(MlogBoundaryAdjudicator.StartBoundaryUnproven, decision.BlockerCode);
        Assert.Null(decision.WatermarkSequence);

        // A trusted checkpoint still allows the ordered read on a read-only standby (it only
        // forbids cleanup), and so does a separately proven safe start.
        var trusted = Evaluate(facts, current: W1Fix06Facts.Checkpoint(5000));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, trusted.Verdict);
        Assert.Equal(5000, trusted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, trusted.Source);

        var proven = W1Fix06Facts.ReadOnlyStandby();
        Assert.False(proven.Mlog.SourceLogCleanupAllowed);
        var provenDecision = Evaluate(proven);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, provenDecision.Verdict);
        Assert.Equal(9000, provenDecision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ProbedSafeBoundary, provenDecision.Source);
    }

    [Fact]
    public async Task Probe_PurgedLogRangeAheadOfCheckpoint_Blocks()
    {
        var facts = await ProbeAsync(W1EFixtures.UnitOracleQuery(
            minimumSequence: 5001, maximumSequence: 5010, rowCount: 10));
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(5010, facts.Mlog.MaxObservedSequence);

        // "earliest provable log start = MIN-1 = 5000" was the falsified contiguous-range premise.
        // A visible MIN alone is no longer a proven lower bound, so the existing trusted
        // checkpoint is NOT invalidated and is neither replaced by MIN-1 nor by MAX.
        var decision = Evaluate(facts, current: W1Fix06Facts.Checkpoint(4000));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.Equal(4000, decision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, decision.Source);
        Assert.Equal(4000, decision.WatermarkSequence);
        Assert.NotEqual(5000, decision.StartSequence);
        Assert.NotEqual(5010, decision.StartSequence);

        // When a safe start IS independently proven (synthetic facts), the purge rule still
        // blocks: earliest provable log start 5000 > trusted checkpoint 4000.
        var proven = W1Fix06Facts.KnownSafeStart(5000, 5010);
        var purged = Evaluate(proven, current: W1Fix06Facts.Checkpoint(4000));
        Assert.Equal(MlogBoundaryVerdict.Blocked, purged.Verdict);
        Assert.Equal("mlog_unclosed_sequence_gaps", purged.BlockerCode);
        Assert.Contains("behind the earliest provable log start", purged.CoverageProof);
    }

    [Fact]
    public async Task Probe_DoesNotDeriveStartFromMax_AndNeverPurges()
    {
        var query = W1EFixtures.UnitOracleQuery();
        var facts = await ProbeAsync(query);

        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.NotEqual(facts.Mlog.MaxObservedSequence, facts.Mlog.SafeNonZeroStartSequence);
        Assert.All(query.Statements, statement =>
        {
            var sql = statement.Sql.TrimStart();
            Assert.StartsWith("SELECT", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DELETE", statement.Sql, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>Overrides only the MIN/MAX/COUNT bounds query; everything else uses the W1E fixture.</summary>
    private sealed class BoundsQuery(Func<OracleCapabilityQueryResult> bounds, IOracleCapabilityQuery inner)
        : IOracleCapabilityQuery
    {
        public List<SqlStatement> Statements { get; } = [];

        public Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct)
        {
            Statements.Add(statement);
            return statement.Sql.Contains("MIN(SEQUENCE$$)", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(bounds())
                : inner.QueryAsync(statement, ct);
        }
    }
}
