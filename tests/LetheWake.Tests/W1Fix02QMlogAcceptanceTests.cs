using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-02 / 08 independent B-group acceptance. Real SyncEngineService + real SqliteStateStore,
/// synthetic capability-probe source and recording sink. The change scenario and the stable
/// control share one setup helper: the only target variable is whether the facts observed after
/// the first PUT still carry a sequence column. The commit-time probe runs after all three writes
/// were verified (batch_evidence == 3 at probe #2); a block keeps those batches, the ledger and
/// the recovery path, but never commits a watermark, acknowledges, or refreshes.
/// </summary>
public sealed class W1Fix02QMlogAcceptanceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix02q-mlog-");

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

    private sealed record RevalidationScenario(
        LetheWakeConfig Config,
        TableSyncConfig Table,
        PipelineIdentity Identity,
        W1Fix02QEventLog Log,
        W1Fix02QSource Source,
        W1Fix02QSink Sink,
        SyncRunReport Report,
        SyncWatermark? Watermark,
        IReadOnlyList<TransferBatch> OpenBatches,
        IReadOnlyList<PendingOperation> Pending,
        long EvidenceAtSecondProbe,
        SqliteStateStore Store);

    /// <summary>
    /// One identical full-MLOG setup for every data point. When
    /// <paramref name="freshFactsAfterFirstPut"/> is null nothing changes; otherwise the first
    /// completed PUT flips the source facts to that object. No other input differs.
    /// </summary>
    private static async Task<RevalidationScenario> RunRevalidationAsync(
        string db,
        SourceCapabilityFacts? freshFactsAfterFirstPut)
    {
        var cfg = W1Fix02QConfig.Mlog(db, initialSequence: null);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;
        var log = new W1Fix02QEventLog();
        var evidenceAtSecondProbe = -1L;
        var source = new W1Fix02QSource(log)
        {
            Facts = W1Fix02QFacts.KnownSafeStart(9000, 9010),
            OnProbe = async probe =>
            {
                if (probe == 2)
                {
                    evidenceAtSecondProbe = await W1Fix02QDb.CountAsync(db, "batch_evidence");
                }
            }
        };
        var flipped = 0;
        var sink = new W1Fix02QSink(log)
        {
            OnPut = freshFactsAfterFirstPut is null
                ? null
                : _ =>
                {
                    if (Interlocked.Exchange(ref flipped, 1) == 0)
                    {
                        source.Facts = freshFactsAfterFirstPut;
                    }
                }
        };
        var store = new SqliteStateStore(db);

        var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
        return new RevalidationScenario(
            cfg,
            table,
            identity,
            log,
            source,
            sink,
            report,
            await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default),
            await store.GetOpenBatchesAsync(identity, default),
            await store.GetPendingAsync(identity, default),
            evidenceAtSecondProbe,
            store);
    }

    [Fact]
    public async Task W1Fix02Q_MlogRevalidation_FactInvalidatedAtFirstPut_BlocksWithFreshFacts_RetainsThreeVerifiedBatches()
    {
        var db = NewDb();
        try
        {
            var scenario = await RunRevalidationAsync(db, W1Fix02QFacts.MissingSequence());
            var error = scenario.Report.ErrorMessage ?? string.Empty;

            Assert.False(scenario.Report.Succeeded, "revalidation should have blocked: " + error);
            Assert.Contains("mlog_sequence_column_missing", error, StringComparison.Ordinal);
            Assert.Equal(2, scenario.Source.ProbeCount);
            Assert.Equal(3, scenario.Sink.StreamLoads.Count);
            Assert.Equal(0, scenario.Source.AckCount);
            Assert.Empty(scenario.Sink.RefreshedMvs);
            Assert.Null(scenario.Watermark);
            Assert.Equal(3, scenario.OpenBatches.Count);
            Assert.All(scenario.OpenBatches, batch =>
            {
                Assert.Equal(BatchStage.Verified, batch.Stage);
                Assert.NotNull(batch.Receipt);
            });
            Assert.Equal(
                scenario.Sink.StreamLoads.Select(load => load.Label).OrderBy(label => label, StringComparer.Ordinal),
                scenario.OpenBatches.Select(batch => batch.Label).OrderBy(label => label, StringComparer.Ordinal));
            Assert.Empty(scenario.Pending);

            var events = scenario.Log.Snapshot();
            Assert.Equal(2, scenario.Log.Count("probe"));
            Assert.Equal(3, scenario.Log.Count("put"));
            Assert.Equal("probe", events[0]);
            Assert.True(scenario.Log.FirstIndex("probe") < scenario.Log.FirstIndex("read:s0"));
            var recheck = scenario.Log.LastIndex("probe");
            Assert.True(recheck > scenario.Log.LastIndex("put"));
            Assert.True(recheck > scenario.Log.LastIndex("progress:visible"));
            Assert.Equal(-1, scenario.Log.LastIndex("progress:committed"));
            Assert.Equal(-1, scenario.Log.LastIndex("refresh"));
            Assert.Equal(-1, scenario.Log.LastIndex("ack"));

            // At probe #2 all three PUTs had already passed receipt verification and were durably
            // recorded as versioned evidence: the recheck observed fresh facts after the writes.
            Assert.Equal(3L, scenario.EvidenceAtSecondProbe);
            Assert.Equal(3L, await W1Fix02QDb.CountAsync(db, "batch_evidence"));
            Assert.Equal(3L, await W1Fix02QDb.CountAsync(db, "batch_evidence_streams"));
            Assert.Equal(3L, await W1Fix02QDb.CountAsync(db, "batch_evidence_idempotency"));
            Assert.Equal(3L, await W1Fix02QDb.CountAsync(db, "transfer_batches"));
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "pending_operations"));
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "sync_watermarks"));
            Assert.Equal(0L, await W1Fix02QDb.CountAsync(db, "pipeline_versions"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_MlogRevalidation_ReopenSqliteRecoveredSource_RestartDoesNotResend()
    {
        var db = NewDb();
        try
        {
            var first = await RunRevalidationAsync(db, W1Fix02QFacts.MissingSequence());
            Assert.False(first.Report.Succeeded, "first run should be blocked: " + first.Report.ErrorMessage);
            Assert.Contains("mlog_sequence_column_missing", first.Report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            var labels = first.Sink.StreamLoads.Select(load => load.Label).ToArray();
            Assert.Equal(3, labels.Length);
            Assert.Equal(2, first.Source.ProbeCount);
            Assert.Null(first.Watermark);
            Assert.Equal(3, first.OpenBatches.Count);
            Assert.All(first.OpenBatches, batch => Assert.Equal(BatchStage.Verified, batch.Stage));

            // Simulate a process restart: release all pools, drop the store reference, reopen the
            // same SQLite file with a fresh store and a fresh engine, then let the source recover.
            TestDatabase.Release(db);
            first.Source.Facts = W1Fix02QFacts.KnownSafeStart(9000, 9010);
            var reopened = new SqliteStateStore(db);
            var second = await new SyncEngineService([first.Source], first.Sink, reopened)
                .RunTableSyncAsync(first.Config, first.Table, SyncMode.Full, default);

            Assert.True(second.Succeeded, second.ErrorMessage);
            Assert.Equal(4, first.Source.ProbeCount);
            Assert.Equal(3, first.Sink.StreamLoads.Count);
            Assert.Equal(labels, first.Sink.StreamLoads.Select(load => load.Label).ToArray());
            Assert.Equal(9000L, (await reopened.GetWatermarkAsync(first.Config.ProjectName, first.Table.Name, default))?.LastSequence);
            Assert.Empty(await reopened.GetOpenBatchesAsync(first.Identity, default));
            Assert.Contains("dws_mes_order_wide", first.Sink.RefreshedMvs);
            Assert.Equal(0, first.Source.AckCount);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_MlogRevalidation_StableControl_OnlyTargetVariableChanged_Succeeds()
    {
        var db = NewDb();
        try
        {
            // Same setup as the change scenario; freshFactsAfterFirstPut is null: the facts stay healthy.
            var scenario = await RunRevalidationAsync(db, null);

            Assert.True(scenario.Report.Succeeded, scenario.Report.ErrorMessage);
            Assert.Equal(2, scenario.Source.ProbeCount);
            Assert.Equal(3, scenario.Sink.StreamLoads.Count);
            Assert.Equal(9000L, scenario.Watermark?.LastSequence);
            Assert.Empty(scenario.OpenBatches);
            Assert.Empty(scenario.Pending);
            Assert.Contains("dws_mes_order_wide", scenario.Sink.RefreshedMvs);
            Assert.Equal(0, scenario.Source.AckCount);
            Assert.Equal(3L, scenario.EvidenceAtSecondProbe);

            Assert.Equal(2, scenario.Log.Count("probe"));
            Assert.True(scenario.Log.LastIndex("probe") > scenario.Log.LastIndex("progress:visible"));
            Assert.True(scenario.Log.LastIndex("progress:committed") > scenario.Log.LastIndex("probe"));
            Assert.True(scenario.Log.LastIndex("refresh") > scenario.Log.LastIndex("progress:committed"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_MlogRevalidation_NormalAppendHigherMax_StillAnchorsAdmitted9000()
    {
        var db = NewDb();
        try
        {
            // Normal append activity after the writes: max_observed 9010 -> 9050 while the proven
            // safe start stays 9000. The commit must keep the admitted anchor and never write 9050.
            var scenario = await RunRevalidationAsync(db, W1Fix02QFacts.KnownSafeStart(9000, 9050));

            Assert.True(scenario.Report.Succeeded, scenario.Report.ErrorMessage);
            Assert.Equal(2, scenario.Source.ProbeCount);
            Assert.Equal(3, scenario.Sink.StreamLoads.Count);
            Assert.Equal(9000L, scenario.Watermark?.LastSequence);
            Assert.NotEqual(9050L, scenario.Watermark?.LastSequence);
            Assert.Empty(scenario.OpenBatches);
            Assert.Contains("dws_mes_order_wide", scenario.Sink.RefreshedMvs);
            Assert.Equal(0, scenario.Source.AckCount);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_MlogPreScanBlocked_ProbesOnce_NoPut_NoWatermark()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db, initialSequence: null);
            var table = cfg.Tables.Single();
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.MissingSequence() };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.FullSplitReads);
            Assert.Equal(0, source.AckCount);
            Assert.Equal(0, sink.StreamLoads.Count);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default));
            Assert.Equal(0, log.CountPrefix("read:"));
            Assert.Equal(-1, log.FirstIndex("put"));
            Assert.Equal(-1, log.FirstIndex("progress:committed"));
            Assert.Equal(-1, log.FirstIndex("refresh"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }
}
