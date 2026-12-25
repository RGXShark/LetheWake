using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Sources.Oracle;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class W4StandbyTests
{
    [Theory]
    [InlineData("+00 00:05:00", 300)]
    [InlineData("+00 00:00:00", 0)]
    public async Task ClockAndLagAloneCannotProveReplay(string lag, int seconds)
    {
        var query = W1EFixtures.UnitOracleQuery(sequenceEnabled: false, withSequenceColumn: false,
            role: "PHYSICAL STANDBY", openMode: "READ ONLY WITH APPLY", lagValue: lag);
        var table = CreateConfig("unused").Tables.Single() with
        {
            SourceSchema = "MES", SourceTable = W1EFixtures.TableName, LookbackSeconds = 120
        };
        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(query, table, default);
        Assert.Equal((double)seconds, facts.TimeBoundary.ReplicationLagSeconds);
        Assert.Null(facts.TimeBoundary.SafeVisibleCommitBoundaryUtc);
        foreach (var op in new[] { PreflightOperation.SyncFull, PreflightOperation.SyncIncremental,
                     PreflightOperation.ScheduledSync, PreflightOperation.InspectReadOnly })
        {
            var checks = StrategyAdvisor.Evaluate(table, null, facts, op);
            var block = Assert.Single(checks, item => item.Code == "source_boundary_unavailable");
            Assert.Equal(op != PreflightOperation.InspectReadOnly, block.BlocksOperation);
            Assert.Equal("standby_reconcile_snapshot", block.NextStepCode);
        }
    }

    [Theory]
    [InlineData(false, false, "snapshot_review_time_columns")]
    [InlineData(true, false, "snapshot_reconcile_deletes")]
    [InlineData(false, true, "snapshot_verify_key")]
    public void UnsequencedLogOffersReviewOnly(bool deletes, bool noKey, string expected)
    {
        var table = CreateConfig("unused").Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog, OracleMlogTable = "MLOG$_UNIT",
            PrimaryKeys = noKey ? [] : ["ORDER_ID"], Columns = ["ORDER_ID", "UPDATE_TIME"]
        };
        var schema = new TableSchema("MES", "UNIT",
            [new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 15, 0),
             new("UPDATE_TIME", CanonicalType.DateTime, "DATE", false)], "w4");
        var items = StrategyAdvisor.Evaluate(table, schema, new SourceCapabilityFacts(),
            PreflightOperation.SyncIncremental, requiresDeletes: deletes);
        Assert.Contains(items, i => i.Code == "mlog_sequence_column_missing" && i.BlocksOperation);
        var advice = Assert.Single(items, i => i.Code == "snapshot_alternative");
        Assert.False(advice.BlocksOperation);
        Assert.Equal(expected, advice.NextStepCode);
        Assert.Equal("UPDATE_TIME", Assert.Single(advice.AffectedColumns));
        Assert.Equal(IncrementalStrategy.OracleMlog, table.IncrementalStrategy);
    }

    private sealed class SwitchingSource(bool switchRole) : FakeSourceAdapter, ISourceCapabilityProbe, ISourceBoundary
    {
        public Task<SyncWatermark> CaptureBoundaryAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult(new SyncWatermark(DateTimeOffset.UnixEpoch, null, DateTimeOffset.UtcNow));

        public int Probes;
        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct)
        {
            var standby = ++Probes == 2 && switchRole;
            return Task.FromResult(new SourceCapabilityFacts
            {
                TimeBoundary = new SourceTimeBoundaryFacts
                {
                    DatabaseRole = standby ? SourceDatabaseRole.PhysicalStandby : SourceDatabaseRole.Primary,
                    IsReadOnly = standby, SafeVisibleCommitBoundaryUtc = DateTimeOffset.MaxValue,
                    ReplicationLagSeconds = 0, VisibilityLagSeconds = 0
                }
            });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullCommitRechecksRole(bool switchRole)
    {
        var dir = Directory.CreateTempSubdirectory("lw-w4-");
        var db = Path.Combine(dir.FullName, "state.db");
        try
        {
            var source = new SwitchingSource(switchRole);
            var sink = new FakeDorisSink();
            var cfg = CreateConfig(db);
            var store = new SqliteStateStore(db);
            var table = cfg.Tables.Single();
            var result = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
            Assert.Equal(2, source.Probes);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.Equal(!switchRole, result.Succeeded);
            var saved = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
            Assert.Equal(!switchRole, saved != null);
            if (switchRole) Assert.Empty(sink.RefreshedMvs);
        }
        finally
        {
            TestDatabase.Release(db);
            dir.Delete(true);
        }
    }
}
