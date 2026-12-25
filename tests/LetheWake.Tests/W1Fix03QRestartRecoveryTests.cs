using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-03 / 08 blind cross-restart evidence. Each "restart" reopens the same SQLite file with a
/// brand-new SqliteStateStore / SyncEngineService / source / sink object graph after clearing the
/// connection pool; no in-memory observation object is carried across the boundary.
/// </summary>
public sealed class W1Fix03QRestartRecoveryTests
{
    private static string[] Labels(IEnumerable<TransferBatch> batches) =>
        batches.Select(batch => batch.Label).OrderBy(label => label, StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistedObservation_ShortenedRangeAfterReopen_BlocksBeforeAnyNewPut(bool prior)
    {
        var stream = W1Fix03QStreams.Get(W1Fix03QStreams.Gamma);
        var firstSpec = W1Fix03QBlindCatalog.RestartShortened(prior);
        using var workspace = new W1Fix03QWorkspace(stream.DirPrefix);
        var db = workspace.NewDb("state");

        var first = await W1Fix03QRunner.RunAsync(firstSpec, db);
        W1Fix03QAsserts.AssertInRun(first);

        TestDatabase.Release(db);
        var beforeReopen = await W1Fix02QDb.SnapshotAsync(db);
        var reopened = new SqliteStateStore(db);
        var persistedOpen = await reopened.GetOpenBatchesAsync(first.Identity, default);
        var persistedWatermark = await reopened.GetWatermarkAsync(first.Config.ProjectName, first.Table.Name, default);
        Assert.Equal(3, persistedOpen.Count);
        Assert.Equal(prior ? stream.Anchor : (long?)null, persistedWatermark?.LastSequence);
        Assert.All(persistedOpen, batch =>
        {
            Assert.Equal(BatchStage.Verified, batch.Stage);
            Assert.NotNull(batch.Receipt);
            Assert.Equal(stream.Anchor, batch.Boundary?.LastSequence);
            Assert.Equal(firstSpec.Before.MinSequence, batch.Boundary?.ObservedMinSequence);
            Assert.Equal(firstSpec.Before.MaxSequence, batch.Boundary?.ObservedMaxSequence);
            Assert.Equal(firstSpec.Before.RowCount, batch.Boundary?.ObservedRowCount);
        });
        Assert.Equal(Labels(first.OpenBatches), Labels(persistedOpen));

        // Restart-equivalent: same SQLite only; the fresh source still reports the shortened range.
        var secondSpec = firstSpec with { Before = firstSpec.After, After = firstSpec.After };
        var second = await W1Fix03QRunner.RunWithConfigAsync(secondSpec, first.Config, db, seedCheckpoint: false);
        W1Fix03QAsserts.AssertResumeBlockedNoNewEffects(second, firstSpec.ExpectedBlocker!, prior ? stream.Anchor : null);
        Assert.Equal(Labels(persistedOpen), Labels(second.OpenBatches));
        Assert.All(second.OpenBatches, batch =>
        {
            Assert.Equal(stream.Anchor, batch.Boundary?.LastSequence);
            Assert.Equal(firstSpec.Before.MinSequence, batch.Boundary?.ObservedMinSequence);
            Assert.Equal(firstSpec.Before.MaxSequence, batch.Boundary?.ObservedMaxSequence);
            Assert.Equal(firstSpec.Before.RowCount, batch.Boundary?.ObservedRowCount);
        });
        W1Fix02QDb.AssertUnchangedExceptFailureAudit(beforeReopen, second.Snapshot, 1);

        W1Fix03QEvidence.Emit(firstSpec.Id, new
        {
            schema = "lethewake.w1-fix03.08.restart-scenario.v1",
            generatedAtUtc = DateTime.UtcNow.ToString("o"),
            scenarioId = firstSpec.Id,
            stream = stream.Key,
            anchor = stream.Anchor,
            prior,
            phase1 = W1Fix03QEvidence.Describe(first),
            afterReopenBeforePhase2 = new
            {
                openCount = persistedOpen.Count,
                openBatches = persistedOpen.Select(batch => W1Fix03QEvidence.Batch(batch)).ToArray(),
                watermark = W1Fix03QEvidence.Watermark(persistedWatermark),
                sqliteTableRowCounts = W1Fix03QEvidence.RowCounts(beforeReopen)
            },
            phase2 = W1Fix03QEvidence.Describe(second),
            checks = new
            {
                sameOpenLabels = true,
                snapshotUnchangedExceptOneFailureAudit = true,
                phase2NewPut = second.Sink.StreamLoads.Count,
                phase2ProbeCount = second.Source.ProbeCount
            }
        });
    }

    [Fact]
    public async Task CorrectedInitialSequence_OnReopen_CannotAdoptShortenedRange_AndSendsZeroPut()
    {
        var stream = W1Fix03QStreams.Get(W1Fix03QStreams.Gamma);
        var firstSpec = W1Fix03QBlindCatalog.RestartCorrectedInitial();
        using var workspace = new W1Fix03QWorkspace(stream.DirPrefix);
        var db = workspace.NewDb("state");

        var first = await W1Fix03QRunner.RunAsync(firstSpec, db);
        W1Fix03QAsserts.AssertInRun(first);

        TestDatabase.Release(db);
        var beforeReopen = await W1Fix02QDb.SnapshotAsync(db);
        var reopened = new SqliteStateStore(db);
        var persistedOpen = await reopened.GetOpenBatchesAsync(first.Identity, default);
        var persistedWatermark = await reopened.GetWatermarkAsync(first.Config.ProjectName, first.Table.Name, default);
        Assert.Equal(3, persistedOpen.Count);
        Assert.Null(persistedWatermark);

        var correctedInitial = firstSpec.After.MinSequence!.Value - 1; // would-be anchor at/just before the shortened min
        var correctedConfig = W1Fix03QConfig.Create(stream, db, correctedInitial);
        Assert.Equal(first.Identity, TablePlan.Create(correctedConfig, correctedConfig.Tables.Single()).Identity);
        var secondSpec = firstSpec with { Before = firstSpec.After, After = firstSpec.After };
        var second = await W1Fix03QRunner.RunWithConfigAsync(secondSpec, correctedConfig, db, seedCheckpoint: false);
        W1Fix03QAsserts.AssertResumeBlockedNoNewEffects(second, firstSpec.ExpectedBlocker!, null);
        Assert.Equal(Labels(persistedOpen), Labels(second.OpenBatches));
        Assert.All(second.OpenBatches, batch =>
        {
            Assert.Equal(stream.Anchor, batch.Boundary?.LastSequence);
            Assert.Equal(firstSpec.Before.MinSequence, batch.Boundary?.ObservedMinSequence);
            Assert.Equal(firstSpec.Before.MaxSequence, batch.Boundary?.ObservedMaxSequence);
            Assert.Equal(firstSpec.Before.RowCount, batch.Boundary?.ObservedRowCount);
        });
        Assert.Equal(second.Spec.After.MinSequence, correctedInitial + 1);
        W1Fix02QDb.AssertUnchangedExceptFailureAudit(beforeReopen, second.Snapshot, 1);

        W1Fix03QEvidence.Emit(firstSpec.Id, new
        {
            schema = "lethewake.w1-fix03.08.restart-scenario.v1",
            generatedAtUtc = DateTime.UtcNow.ToString("o"),
            scenarioId = firstSpec.Id,
            stream = stream.Key,
            anchor = stream.Anchor,
            prior = false,
            correctedInitialSequence = correctedInitial,
            phase1 = W1Fix03QEvidence.Describe(first),
            afterReopenBeforePhase2 = new
            {
                openCount = persistedOpen.Count,
                openBatches = persistedOpen.Select(batch => W1Fix03QEvidence.Batch(batch)).ToArray(),
                watermark = W1Fix03QEvidence.Watermark(persistedWatermark),
                sqliteTableRowCounts = W1Fix03QEvidence.RowCounts(beforeReopen)
            },
            phase2 = W1Fix03QEvidence.Describe(second),
            checks = new
            {
                sameOpenLabels = true,
                snapshotUnchangedExceptOneFailureAudit = true,
                correctedInitialWouldBeNewMinMinusOne = true,
                phase2NewPut = second.Sink.StreamLoads.Count,
                phase2ProbeCount = second.Source.ProbeCount
            }
        });
    }

    [Fact]
    public async Task OldFormatBoundaryWithoutObservation_ReopenStopsAsResumeCoverageUnproven()
    {
        var stream = W1Fix03QStreams.Get(W1Fix03QStreams.Gamma);
        using var workspace = new W1Fix03QWorkspace(stream.DirPrefix);
        var db = workspace.NewDb("state");
        var cfg = W1Fix03QConfig.Create(stream, db, stream.Anchor);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;

        // Seed an old-format open batch: the probe facts have NO new observation fields, exactly the
        // shape a pre-fix03 interrupted run would have persisted. A post-PUT sequence-column loss
        // makes the first run fail after the three verified writes, leaving those old-format batches.
        var goodFacts = await W1Fix03QOracleProbe.ObserveAsync(stream, W1Fix03QObservation.Range(50868, 51755));
        var legacyFacts = goodFacts with
        {
            Mlog = goodFacts.Mlog with
            {
                MinObservedSequence = null,
                MaxObservedSequence = null,
                ObservedRowCount = null,
                ObservedRangeUnavailable = false
            }
        };
        Assert.Equal(50868, goodFacts.Mlog.MinObservedSequence);
        Assert.Equal(51755, goodFacts.Mlog.MaxObservedSequence);
        Assert.Equal(888, goodFacts.Mlog.ObservedRowCount);
        Assert.Null(legacyFacts.Mlog.MinObservedSequence);
        Assert.Null(legacyFacts.Mlog.MaxObservedSequence);
        Assert.Null(legacyFacts.Mlog.ObservedRowCount);
        Assert.False(legacyFacts.Mlog.ObservedRangeUnavailable);

        var lostSequenceFacts = await W1Fix03QOracleProbe.ObserveAsync(
            stream, W1Fix03QObservation.Range(50868, 51755).WithoutSequenceColumn());
        Assert.False(lostSequenceFacts.Mlog.HasSequenceColumn);

        var log = new W1Fix02QEventLog();
        var source = new W1Fix02QSource(log) { Facts = legacyFacts };
        var sink = new W1Fix03QSink(log, stream.MvName) { OnPut = _ => source.Facts = lostSequenceFacts };
        var store = new SqliteStateStore(db);
        var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
        var watermark = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
        var open = await store.GetOpenBatchesAsync(identity, default);
        var pending = await store.GetPendingAsync(identity, default);
        var snapshot = await W1Fix02QDb.SnapshotAsync(db);
        var rawCheckpoint = await W1Fix03QRaw.CheckpointJsonAsync(db);

        Assert.False(report.Succeeded, report.ErrorMessage);
        Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, source.ProbeCount);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Equal(0, source.AckCount);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(pending);
        Assert.Equal(3, open.Count);
        Assert.Null(watermark);
        Assert.All(open, batch =>
        {
            Assert.Equal(BatchStage.Verified, batch.Stage);
            Assert.NotNull(batch.Receipt);
            Assert.Equal(stream.Anchor, batch.Boundary?.LastSequence);
            Assert.Null(batch.Boundary?.ObservedMinSequence);
            Assert.Null(batch.Boundary?.ObservedMaxSequence);
            Assert.Null(batch.Boundary?.ObservedRowCount);
        });

        TestDatabase.Release(db);
        var beforeReopen = await W1Fix02QDb.SnapshotAsync(db);
        var reopened = new SqliteStateStore(db);
        var persistedOpen = await reopened.GetOpenBatchesAsync(identity, default);
        var persistedWatermark = await reopened.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
        Assert.Equal(3, persistedOpen.Count);
        Assert.All(persistedOpen, batch =>
        {
            Assert.Null(batch.Boundary?.ObservedMinSequence);
            Assert.Null(batch.Boundary?.ObservedMaxSequence);
            Assert.Null(batch.Boundary?.ObservedRowCount);
        });
        Assert.Null(persistedWatermark);

        // Restart sees the shortened range 51567..51767. With no old observation to compare, the
        // conservative legacy-resume stop must win: never adopt the shortened range as a new baseline.
        var phase2Spec = new W1Fix03QScenarioSpec(
            "R-GAMMA-LEGACY-OLD-FORMAT-RESTART", W1Fix03QStreams.Gamma, false,
            W1Fix03QObservation.Range(51567, 51767), W1Fix03QObservation.Range(51567, 51767),
            false, "mlog_resume_coverage_unproven");
        var second = await W1Fix03QRunner.RunWithConfigAsync(phase2Spec, cfg, db, seedCheckpoint: false);
        W1Fix03QAsserts.AssertResumeBlockedNoNewEffects(second, "mlog_resume_coverage_unproven", null);
        Assert.Equal(Labels(persistedOpen), Labels(second.OpenBatches));
        Assert.All(second.OpenBatches, batch =>
        {
            Assert.Equal(stream.Anchor, batch.Boundary?.LastSequence);
            Assert.Null(batch.Boundary?.ObservedMinSequence);
            Assert.Null(batch.Boundary?.ObservedMaxSequence);
            Assert.Null(batch.Boundary?.ObservedRowCount);
        });
        W1Fix02QDb.AssertUnchangedExceptFailureAudit(beforeReopen, second.Snapshot, 1);
        W1Fix03QEvidence.Emit(phase2Spec.Id, new
        {
            schema = "lethewake.w1-fix03.08.restart-scenario.v1",
            generatedAtUtc = DateTime.UtcNow.ToString("o"),
            scenarioId = phase2Spec.Id,
            stream = stream.Key,
            anchor = stream.Anchor,
            prior = false,
            phase1 = new
            {
                report = new { succeeded = report.Succeeded, errorMessage = report.ErrorMessage },
                probeCount = source.ProbeCount,
                fullSplitReads = source.FullSplitReads,
                incrementalReads = source.IncrementalReads,
                ackCount = source.AckCount,
                putCount = sink.StreamLoads.Count,
                putLabels = sink.StreamLoads.Select(load => load.Label).ToArray(),
                refreshCount = sink.RefreshedMvs.Count,
                refreshedMvs = sink.RefreshedMvs.ToArray(),
                replaceCount = sink.ReplacedPartitions.Count,
                watermark = W1Fix03QEvidence.Watermark(watermark),
                openCount = open.Count,
                openBatches = open.Select(batch => W1Fix03QEvidence.Batch(batch)).ToArray(),
                pendingCount = pending.Count,
                events = log.Snapshot(),
                rawCheckpointJson = rawCheckpoint,
                sqliteTableRowCounts = W1Fix03QEvidence.RowCounts(snapshot),
                legacySeedShape = new
                {
                    minObservedSequence = legacyFacts.Mlog.MinObservedSequence,
                    maxObservedSequenceOldField = legacyFacts.Mlog.MaxObservedSequence,
                    observedRowCount = legacyFacts.Mlog.ObservedRowCount,
                    observedRangeUnavailable = legacyFacts.Mlog.ObservedRangeUnavailable,                    lostSequenceHasColumn = lostSequenceFacts.Mlog.HasSequenceColumn
                }
            },
            afterReopenBeforePhase2 = new
            {
                openCount = persistedOpen.Count,
                openBatches = persistedOpen.Select(batch => W1Fix03QEvidence.Batch(batch)).ToArray(),
                watermark = W1Fix03QEvidence.Watermark(persistedWatermark),
                sqliteTableRowCounts = W1Fix03QEvidence.RowCounts(beforeReopen)
            },
            phase2 = W1Fix03QEvidence.Describe(second),
            checks = new
            {
                sameOpenLabels = true,
                snapshotUnchangedExceptOneFailureAudit = true,
                oldFormatObservedFieldsAllNull = true,
                phase2NewPut = second.Sink.StreamLoads.Count,
                phase2ProbeCount = second.Source.ProbeCount
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoverageRecoveredOnReopen_ClosesVerifiedBatches_WithoutDuplicatePut(bool prior)
    {
        var stream = W1Fix03QStreams.Get(W1Fix03QStreams.Gamma);
        var firstSpec = W1Fix03QBlindCatalog.RestartRecoverySeed(prior);
        using var workspace = new W1Fix03QWorkspace(stream.DirPrefix);
        var db = workspace.NewDb("state");

        var first = await W1Fix03QRunner.RunAsync(firstSpec, db);
        W1Fix03QAsserts.AssertInRun(first);

        TestDatabase.Release(db);
        var reopened = new SqliteStateStore(db);
        var persistedOpen = await reopened.GetOpenBatchesAsync(first.Identity, default);
        var persistedWatermark = await reopened.GetWatermarkAsync(first.Config.ProjectName, first.Table.Name, default);
        Assert.Equal(3, persistedOpen.Count);
        Assert.Equal(prior ? stream.Anchor : (long?)null, persistedWatermark?.LastSequence);
        Assert.Equal(Labels(first.OpenBatches), Labels(persistedOpen));

        // Coverage is restored (the originally admitted range is visible again). A restart must
        // close the already-verified batches without another PUT/ack; the source is probed anew.
        var secondSpec = firstSpec with
        {
            Before = firstSpec.Before,
            After = firstSpec.Before,
            ExpectSuccess = true,
            ExpectedBlocker = null
        };
        var second = await W1Fix03QRunner.RunWithConfigAsync(secondSpec, first.Config, db, seedCheckpoint: false);
        W1Fix03QAsserts.AssertRecoveredCommitWithoutResend(second, stream);
        Assert.Equal(0, second.Source.IncrementalReads);
        Assert.Equal(0, second.Log.Count("put"));

        W1Fix03QEvidence.Emit(firstSpec.Id, new
        {
            schema = "lethewake.w1-fix03.08.restart-scenario.v1",
            generatedAtUtc = DateTime.UtcNow.ToString("o"),
            scenarioId = firstSpec.Id,
            stream = stream.Key,
            anchor = stream.Anchor,
            prior,
            phase1 = W1Fix03QEvidence.Describe(first),
            afterReopenBeforePhase2 = new
            {
                openCount = persistedOpen.Count,
                openBatches = persistedOpen.Select(batch => W1Fix03QEvidence.Batch(batch)).ToArray(),
                watermark = W1Fix03QEvidence.Watermark(persistedWatermark)
            },
            phase2 = W1Fix03QEvidence.Describe(second),
            checks = new
            {
                sameOpenLabels = true,
                recoveredCloseWithoutDuplicatePut = true,
                phase2NewPut = second.Sink.StreamLoads.Count,
                phase2ProbeCount = second.Source.ProbeCount,
                phase2FullSplitReads = second.Source.FullSplitReads
            }
        });
    }
}
