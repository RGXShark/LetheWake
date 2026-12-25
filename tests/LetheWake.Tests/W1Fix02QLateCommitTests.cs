using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-02 / 08 independent late-commit prefix counterexample. Visible range 1001..1003 is
/// contiguous but cannot prove that 1000 is absent: the lower prefix can still be in an open
/// transaction and commit only after the full scan. The fixed mapping never derives MIN-1=1000
/// (or 999 after 1000 commits); the engine therefore blocks a proof-less probe before any read.
/// If a (synthetic, pre-fix style) probed boundary 1000 was already admitted, fresh facts showing
/// the lower prefix (999) block the commit as mlog_late_commit_below_boundary and never persist
/// 1000. The stable control differs only in that the lower commit does not happen.
/// </summary>
public sealed class W1Fix02QLateCommitTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix02q-late-");

    public void Dispose()
    {
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string NewDb() => Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N") + ".db");

    private sealed record LateScenario(
        LetheWakeConfig Config,
        TableSyncConfig Table,
        PipelineIdentity Identity,
        W1Fix02QEventLog Log,
        W1Fix02QSource Source,
        W1Fix02QSink Sink,
        SyncRunReport Report,
        SyncWatermark? Watermark,
        IReadOnlyList<TransferBatch> OpenBatches);

    private static async Task<LateScenario> RunLateAsync(
        string db,
        SourceCapabilityFacts initialFacts,
        SourceCapabilityFacts? factsAfterFirstPut)
    {
        var cfg = W1Fix02QConfig.Mlog(db, initialSequence: null);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;
        var log = new W1Fix02QEventLog();
        var source = new W1Fix02QSource(log) { Facts = initialFacts };
        var flipped = 0;
        var sink = new W1Fix02QSink(log)
        {
            OnPut = factsAfterFirstPut is null
                ? null
                : _ =>
                {
                    if (Interlocked.Exchange(ref flipped, 1) == 0)
                    {
                        source.Facts = factsAfterFirstPut;
                    }
                }
        };
        var store = new SqliteStateStore(db);
        var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
        return new LateScenario(
            cfg,
            table,
            identity,
            log,
            source,
            sink,
            report,
            await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default),
            await store.GetOpenBatchesAsync(identity, default));
    }

    private static OracleSourceCapability Capability(long minimum, long maximum, long rows) => new()
    {
        Schema = "MES",
        Table = "WORK_ORDER",
        Columns = ["ORDER_ID", "SEQUENCE$$", "DMLTYPE$$"],
        PrimaryKeyColumns = ["ORDER_ID"],
        Mlog = new OracleMlogFacts
        {
            TableName = "MLOG$_WORK_ORDER",
            MetadataFound = true,
            SequenceEnabled = true,
            PrimaryKeyEnabled = true,
            Columns = ["ORDER_ID", "SEQUENCE$$", "DMLTYPE$$"],
            MinimumSequence = minimum,
            MaximumSequence = maximum,
            RowCount = rows
        },
        Role = new SourceRoleFacts
        {
            Role = SourceDatabaseRole.Primary,
            OpenMode = SourceOpenMode.ReadWrite
        },
        Unknowns = []
    };

    [Fact]
    public void W1Fix02Q_LateCommit_VisibleRangeMapping_1001To1003Then1000Commits_NeverDerives1000Or999()
    {
        var table = W1Fix02QConfig.Mlog(Path.Combine(_directory.FullName, "not-a-database.db"), initialSequence: null)
            .Tables.Single();

        // First observation: visible rows 1001..1003 are contiguous (COUNT == MAX - MIN + 1).
        var before = SourceCapabilityMapping.ToMlogSequenceFacts(Capability(1001, 1003, 3), table);
        Assert.True(before.HasSequenceColumn);
        Assert.True(before.DedicatedMlog);
        Assert.Null(before.SafeNonZeroStartSequence);
        Assert.Equal(1003, before.MaxObservedSequence);
        Assert.Empty(before.UnclosedSequenceGaps);
        Assert.True(before.SourceLogCleanupAllowed);
        Assert.Null(before.BlockerCode);

        // After the full scan the late transaction commits 1000: the visible range is now 1000..1003
        // (COUNT=4). It still is only an observation: MIN-1=999 is not a safe start either.
        var after = SourceCapabilityMapping.ToMlogSequenceFacts(Capability(1000, 1003, 4), table);
        Assert.Null(after.SafeNonZeroStartSequence);
        Assert.Equal(1003, after.MaxObservedSequence);
        Assert.Empty(after.UnclosedSequenceGaps);
        Assert.True(after.SourceLogCleanupAllowed);
        Assert.Null(after.BlockerCode);

        Assert.NotEqual(1000L, before.SafeNonZeroStartSequence);
        Assert.NotEqual(1003L, before.SafeNonZeroStartSequence);
        Assert.NotEqual(0L, before.SafeNonZeroStartSequence);
        Assert.NotEqual(999L, after.SafeNonZeroStartSequence);
        Assert.NotEqual(1000L, after.SafeNonZeroStartSequence);
        Assert.NotEqual(1003L, after.SafeNonZeroStartSequence);
    }

    [Fact]
    public async Task W1Fix02Q_LateCommit_RealMappingFactsWithoutProof_BlockedBeforeScan_NoPut_NoWatermark()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db, initialSequence: null);
            var table = cfg.Tables.Single();
            var mapped = SourceCapabilityMapping.ToMlogSequenceFacts(Capability(1001, 1003, 3), table);
            Assert.Null(mapped.SafeNonZeroStartSequence);
            var initialFacts = new SourceCapabilityFacts
            {
                TimeBoundary = W1Fix02QFacts.KnownSafeStart().TimeBoundary,
                Mlog = mapped,
                BlockerCode = mapped.BlockerCode
            };

            var scenario = await RunLateAsync(db, initialFacts, null);
            var error = scenario.Report.ErrorMessage ?? string.Empty;

            Assert.False(scenario.Report.Succeeded, "a contiguous visible range must not admit a guessed start: " + error);
            Assert.Contains("mlog_start_boundary_unproven", error, StringComparison.Ordinal);
            Assert.Equal(1, scenario.Source.ProbeCount);
            Assert.Equal(0, scenario.Source.FullSplitReads);
            Assert.Equal(0, scenario.Source.AckCount);
            Assert.Equal(0, scenario.Sink.StreamLoads.Count);
            Assert.Empty(scenario.Sink.RefreshedMvs);
            Assert.Null(scenario.Watermark);
            Assert.Equal(-1, scenario.Log.FirstIndex("put"));
            Assert.Equal(0, scenario.Log.CountPrefix("read:"));
            Assert.Equal(-1, scenario.Log.FirstIndex("progress:committed"));
            Assert.Equal(-1, scenario.Log.FirstIndex("refresh"));
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "sync_watermarks"));
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "batch_evidence"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_LateCommit_BelowAdmittedBoundaryAfterFullScan_BlocksLatePrefix_NoWatermark()
    {
        var db = NewDb();
        try
        {
            // Synthetic pre-fix evidence: "visible 1001..1003 => MIN-1=1000" was admitted as a
            // probed safe start. After the full scan the late row 1000 commits, so fresh evidence
            // exposes the lower prefix (999 would be the old MIN-1). The commit must block, not
            // adopt 1000 or 999, and must keep the three already-written Verified batches.
            var scenario = await RunLateAsync(
                db,
                W1Fix02QFacts.KnownSafeStart(1000, 1003),
                W1Fix02QFacts.KnownSafeStart(999, 1003));
            var error = scenario.Report.ErrorMessage ?? string.Empty;

            Assert.False(scenario.Report.Succeeded, "late-commit prefix must block: " + error);
            Assert.Contains("mlog_late_commit_below_boundary", error, StringComparison.Ordinal);
            Assert.Equal(2, scenario.Source.ProbeCount);
            Assert.Equal(3, scenario.Sink.StreamLoads.Count);
            Assert.True(scenario.Log.LastIndex("probe") > scenario.Log.LastIndex("progress:visible"));
            Assert.Equal(-1, scenario.Log.FirstIndex("progress:committed"));
            Assert.Equal(-1, scenario.Log.FirstIndex("refresh"));
            Assert.Null(scenario.Watermark);
            Assert.Equal(0, scenario.Source.AckCount);
            Assert.Empty(scenario.Sink.RefreshedMvs);
            Assert.Equal(3, scenario.OpenBatches.Count);
            Assert.All(scenario.OpenBatches, batch =>
            {
                Assert.Equal(BatchStage.Verified, batch.Stage);
                Assert.NotNull(batch.Receipt);
            });
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "sync_watermarks"));
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "pipeline_versions"));
            Assert.Equal(3L, await W1Fix02QDb.CountAsync(db, "batch_evidence"));
            Assert.Equal(3L, await W1Fix02QDb.CountAsync(db, "batch_evidence_idempotency"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_LateCommit_StableControl_OnlyLowerCommitVariableAbsent_StillCommitsAdmitted1000()
    {
        var db = NewDb();
        try
        {
            // Identical to the late-commit block scenario except that sequence 1000 does not commit
            // after the scan: the admitted (synthetic) proof 1000 remains valid and is persisted.
            var scenario = await RunLateAsync(db, W1Fix02QFacts.KnownSafeStart(1000, 1003), null);

            Assert.True(scenario.Report.Succeeded, scenario.Report.ErrorMessage);
            Assert.Equal(2, scenario.Source.ProbeCount);
            Assert.Equal(3, scenario.Sink.StreamLoads.Count);
            Assert.Equal(1000L, scenario.Watermark?.LastSequence);
            Assert.Empty(scenario.OpenBatches);
            Assert.Contains("dws_mes_order_wide", scenario.Sink.RefreshedMvs);
            Assert.Equal(0, scenario.Source.AckCount);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }
}
