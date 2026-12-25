using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sources.MySql;
using LetheWake.Sources.Oracle;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Aligns 06-E source facts with the frozen 01-I contract DTOs (SourceCapabilityFacts /
/// SourceTimeBoundaryFacts / SourceMlogSequenceFacts / SourceSequenceGap) consumed by 05-C2.
/// </summary>
public sealed class W1EContractFactsTests
{
    [Fact]
    public async Task FrozenFacts_PrimarySequencedMlog_AreMapped()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: true, withSequenceColumn: true);
        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.Equal(1, facts.FormatVersion);
        Assert.Equal(SourceDatabaseRole.Primary, facts.TimeBoundary.DatabaseRole);
        Assert.False(facts.TimeBoundary.IsReadOnly);
        Assert.Null(facts.TimeBoundary.ReplicationLagSeconds);
        Assert.Equal(0d, facts.TimeBoundary.VisibilityLagSeconds);
        Assert.Equal(new DateTimeOffset(W1EFixtures.Clock), facts.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        Assert.False(facts.TimeBoundary.PermissionDenied);
        Assert.False(facts.TimeBoundary.FutureTimestampObserved);
        Assert.Null(facts.TimeBoundary.BlockerCode);

        Assert.True(facts.Mlog.HasSequenceColumn);
        Assert.True(facts.Mlog.DedicatedMlog);
        // fix02 (lead-approved, review B): a contiguous visible MIN/MAX/COUNT range is only an
        // observation; it cannot prove that no lower sequence is still uncommitted. MIN-1 is
        // no longer derived as a safe start. Observed bounds stay reported.
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1003, facts.Mlog.MaxObservedSequence);
        Assert.Empty(facts.Mlog.UnclosedSequenceGaps);
        Assert.True(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Null(facts.Mlog.BlockerCode);
        Assert.Null(facts.BlockerCode);
    }

    [Fact]
    public async Task FrozenFacts_StandbyLag300_VisibleBoundaryIsClockMinusLag_AndCleanupBlocked()
    {
        var query = W1EFixtures.UnitOracleQuery(
            role: "PHYSICAL STANDBY", openMode: "READ ONLY WITH APPLY", lagValue: "+00 00:05:00");
        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.Equal(SourceDatabaseRole.PhysicalStandby, facts.TimeBoundary.DatabaseRole);
        Assert.True(facts.TimeBoundary.IsReadOnly);
        Assert.Equal(300d, facts.TimeBoundary.ReplicationLagSeconds);
        Assert.Equal(300d, facts.TimeBoundary.VisibilityLagSeconds);
        Assert.Equal(new DateTimeOffset(W1EFixtures.Clock - TimeSpan.FromSeconds(300)),
            facts.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        Assert.Null(facts.TimeBoundary.BlockerCode);

        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Equal("source_read_only", facts.Mlog.BlockerCode);
        Assert.Equal("source_read_only", facts.BlockerCode);
    }

    [Fact]
    public async Task FrozenFacts_RolePermissionDenied_IsUnknown_WithPermissionFlag()
    {
        var query = W1EFixtures.UnitOracleQuery(roleError: 942);
        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.Equal(SourceDatabaseRole.Unknown, facts.TimeBoundary.DatabaseRole);
        Assert.Null(facts.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        Assert.Equal("source_role_unknown", facts.TimeBoundary.BlockerCode);
        Assert.True(facts.TimeBoundary.PermissionDenied);
        Assert.Equal("source_role_unknown", facts.BlockerCode);
        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
    }

    [Fact]
    public async Task FrozenFacts_MlogWithoutSequenceColumn_CannotBeOrderedCdc()
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: false, withSequenceColumn: false);
        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.False(facts.Mlog.HasSequenceColumn);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Equal("mlog_sequence_disabled", facts.Mlog.BlockerCode);
        Assert.Equal("mlog_sequence_disabled", facts.BlockerCode);
    }

    [Fact]
    public async Task FrozenFacts_SharedMlog_CleanupIsForbidden()
    {
        var query = W1EFixtures.UnitOracleQuery();
        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(dedicated: false), CancellationToken.None);

        Assert.False(facts.Mlog.DedicatedMlog);
        Assert.False(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Equal("mlog_shared_log", facts.Mlog.BlockerCode);
    }

    [Fact]
    public async Task FrozenFacts_PersistedUnclosedGaps_AreInclusiveRanges_ConfirmedIsExcluded()
    {
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            W1EFixtures.UnitOracleQuery(), "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName,
            CancellationToken.None);
        var gap = new OracleMlogGapFact { FromExclusive = 1000, ToExclusive = 1002, SeenCount = 1 };
        var confirmed = new OracleMlogGapFact
        {
            FromExclusive = 1100, ToExclusive = 1105, SeenCount = 1,
            ConfirmedAtUtc = DateTimeOffset.UtcNow
        };

        var facts = SourceCapabilityMapping.ToCapabilityFacts(
            capability, W1EFixtures.OracleMlogTable(), W1EFixtures.Clock, [gap, confirmed]);

        var only = Assert.Single(facts.Mlog.UnclosedSequenceGaps);
        Assert.Equal(new SourceSequenceGap(1001, 1001), only);
    }

    [Fact]
    public void FrozenFacts_Unknown_IsConservative()
    {
        Assert.Equal(SourceDatabaseRole.Unknown, SourceCapabilityFacts.Unknown.TimeBoundary.DatabaseRole);
        Assert.Null(SourceCapabilityFacts.Unknown.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        Assert.Null(SourceCapabilityFacts.Unknown.TimeBoundary.IsReadOnly);
        Assert.False(SourceCapabilityFacts.Unknown.Mlog.HasSequenceColumn);
        Assert.False(SourceCapabilityFacts.Unknown.Mlog.DedicatedMlog);
        Assert.False(SourceCapabilityFacts.Unknown.Mlog.SourceLogCleanupAllowed);
        Assert.Empty(SourceCapabilityFacts.Unknown.Mlog.UnclosedSequenceGaps);
        Assert.Equal("source_capability_unobserved", SourceCapabilityFacts.Unknown.BlockerCode);
    }

    [Fact]
    public void FrozenFacts_BlockerCodeMapping_UsesContractVocabulary()
    {
        Assert.Equal("replication_lag_unverified", SourceCapabilityMapping.ToBlockerCode("dg_lag_unverified"));
        Assert.Equal("source_role_unknown", SourceCapabilityMapping.ToBlockerCode("source_role_unknown"));
        Assert.Equal("source_capability_unobserved", SourceCapabilityMapping.ToBlockerCode(null));

        var standby = new SourceRoleFacts
        {
            Role = SourceDatabaseRole.PhysicalStandby, OpenMode = SourceOpenMode.ReadOnlyWithApply, ApplyLag = null
        };
        var time = SourceCapabilityMapping.ToTimeBoundaryFacts(standby, W1EFixtures.Clock);
        Assert.Null(time.SafeVisibleCommitBoundaryUtc);
        Assert.Equal("replication_lag_unverified", time.BlockerCode);
        Assert.Null(time.VisibilityLagSeconds);
        Assert.True(time.IsReadOnly);
    }

    [Fact]
    public void FrozenFacts_FutureTimestampObserved_PassesThrough()
    {
        var time = SourceCapabilityMapping.ToTimeBoundaryFacts(
            W1EFixtures.PrimaryReadWrite, W1EFixtures.Clock, futureTimestampObserved: true);
        Assert.True(time.FutureTimestampObserved);
        Assert.Equal(new DateTimeOffset(W1EFixtures.Clock), time.SafeVisibleCommitBoundaryUtc);
    }

    [Fact]
    public void FrozenFacts_AdaptersImplementTheOptionalContractProbe()
    {
        Assert.IsAssignableFrom<ISourceCapabilityProbe>(new OracleSourceAdapter());
        Assert.IsAssignableFrom<ISourceCapabilityProbe>(new MySqlSourceAdapter());
    }
}