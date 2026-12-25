using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Sources.Oracle;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix03 / 05 (B-01): engine-level timing proof that the real SyncEngineService consumes the
/// Oracle capability probe + MlogBoundaryAdjudicator coverage verdicts, persists the admitted
/// MLOG range observation on the open batches' existing SQLite boundary JSON, and blocks a
/// restart before any new read/PUT/refresh/ack/commit. No test here derives a safe start from
/// MIN/MAX/COUNT: the real OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync is used for
/// every ranged observation and the sink/source rows are synthetic in-memory doubles.
/// </summary>
public sealed class W1Fix03A05MlogCoverageEngineTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix03a05-");

    private string Db => Path.Combine(_directory.FullName, "state.db");

    public void Dispose()
    {
        TestDatabase.Release(Db);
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

    // ------------------------------------------------------------ commit-time coverage matrix

    [Theory]
    // explicit InitialSequence = 4000 (prior=false) and existing checkpoint = 4000 (prior=true)
    [InlineData(4001L, 5010L, 4001L, 5010L, false, true)]   // stable
    [InlineData(4001L, 5010L, 4001L, 5010L, true, true)]    // stable
    [InlineData(4001L, 5010L, 4001L, 5050L, false, true)]   // normal append
    [InlineData(4001L, 5010L, 4001L, 5050L, true, true)]    // normal append
    [InlineData(4001L, 5010L, 5001L, 5010L, false, false)]  // required prefix lost
    [InlineData(4001L, 5010L, 5001L, 5010L, true, false)]   // required prefix lost
    [InlineData(4001L, 5010L, 5001L, 5050L, false, false)]  // shortened while appending
    [InlineData(4001L, 5010L, 5001L, 5050L, true, false)]   // shortened while appending
    [InlineData(3001L, 5010L, 4001L, 5010L, false, true)]   // only history before the anchor cleaned
    [InlineData(3001L, 5010L, 4001L, 5010L, true, true)]    // only history before the anchor cleaned
    public async Task FullMlog_CommitRecheck_ConsumesCoverageVerdict(
        long firstMin, long firstMax, long secondMin, long secondMax, bool prior, bool expectCommit)
    {
        var cfg = CreateMlogConfig(Db, initialSequence: prior ? null : 4000L);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;
        if (prior)
        {
            await SeedCheckpointAsync(identity);
        }

        var log = new W1Fix02QEventLog();
        var source = new W1Fix03A05OracleProbeSource(firstMin, firstMax);
        var sink = new W1Fix02QSink(log) { OnPut = _ => source.SetRange(secondMin, secondMax) };
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        var watermark = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
        var open = await store.GetOpenBatchesAsync(identity, default);
        var note = $"prior={prior}, {firstMin}..{firstMax} -> {secondMin}..{secondMax}, " +
                   $"probes={source.ProbeCount}, puts={sink.StreamLoads.Count}, saved={watermark?.LastSequence}, " +
                   $"open={open.Count}, refresh={sink.RefreshedMvs.Count}, error={report.ErrorMessage}";

        // Both the pre-scan admission probe and the post-write re-probe are real Oracle probes.
        Assert.Equal(2, source.ProbeCount);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Equal(0, source.AckCount);
        Assert.Empty(await store.GetPendingAsync(identity, default));

        if (expectCommit)
        {
            Assert.True(report.Succeeded, note);
            Assert.Equal(4000, watermark?.LastSequence);
            Assert.Null(watermark?.ObservedMinSequence);
            Assert.Null(watermark?.ObservedMaxSequence);
            Assert.Null(watermark?.ObservedRowCount);
            Assert.Empty(open);
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
            Assert.DoesNotContain("Observed", await RawCheckpointJsonAsync(Db) ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("progress:committed", log.Snapshot());
        }
        else
        {
            Assert.False(report.Succeeded, note);
            Assert.Contains("mlog_log_purged_past_boundary", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(3, open.Count);
            Assert.All(open, batch => Assert.Equal(BatchStage.Verified, batch.Stage));
            Assert.All(open, batch => Assert.NotNull(batch.Receipt));
            Assert.Equal(sink.StreamLoads.Select(load => load.Label), open.Select(batch => batch.Label));
            Assert.All(open, batch => Assert.Equal(4001, batch.Boundary?.ObservedMinSequence));
            Assert.All(open, batch => Assert.Equal(5010, batch.Boundary?.ObservedMaxSequence));
            Assert.All(open, batch => Assert.Equal(1010, batch.Boundary?.ObservedRowCount));
            Assert.All(open, batch => Assert.Equal(4000, batch.Boundary?.LastSequence));
            Assert.Empty(sink.RefreshedMvs);
            Assert.DoesNotContain("progress:committed", log.Snapshot());
            if (prior)
            {
                Assert.Equal(4000, watermark?.LastSequence);
            }
            else
            {
                Assert.Null(watermark);
            }

            Assert.Null(watermark?.ObservedMinSequence);
            Assert.Null(watermark?.ObservedMaxSequence);
            Assert.Null(watermark?.ObservedRowCount);
        }
    }

    // -------------------------------------------------------------- cross-restart evidence

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_WithPersistedObservation_ShortenedPrefixBlocksBeforeAnyNewWrite(bool prior)
    {
        var cfg = CreateMlogConfig(Db, initialSequence: prior ? null : 4000L);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;
        if (prior)
        {
            await SeedCheckpointAsync(identity);
        }

        var firstLog = new W1Fix02QEventLog();
        var firstSource = new W1Fix03A05OracleProbeSource(4001, 5010);
        var firstSink = new W1Fix02QSink(firstLog) { OnPut = _ => firstSource.SetRange(5001, 5010) };
        var firstStore = new SqliteStateStore(Db);
        var first = await new SyncEngineService([firstSource], firstSink, firstStore, progress: new W1Fix02QProgress(firstLog))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        Assert.False(first.Succeeded, first.ErrorMessage);
        Assert.Contains("mlog_log_purged_past_boundary", first.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, firstSource.ProbeCount);
        Assert.Equal(3, firstSink.StreamLoads.Count);
        Assert.Equal(0, firstSource.AckCount);
        Assert.Empty(firstSink.RefreshedMvs);
        Assert.Equal(3, (await firstStore.GetOpenBatchesAsync(identity, default)).Count);
        Assert.Empty(await firstStore.GetPendingAsync(identity, default));
        if (prior)
        {
            Assert.Equal(4000, (await firstStore.GetWatermarkAsync(cfg.ProjectName, table.Name, default))?.LastSequence);
        }
        else
        {
            Assert.Null(await firstStore.GetWatermarkAsync(cfg.ProjectName, table.Name, default));
        }

        // Reopen the same SQLite file: the admission observation must be on disk, not in process memory.
        TestDatabase.Release(Db);
        var reopened = new SqliteStateStore(Db);
        var persisted = await reopened.GetOpenBatchesAsync(identity, default);
        Assert.Equal(3, persisted.Count);
        Assert.All(persisted, batch => Assert.Equal(4000, batch.Boundary?.LastSequence));
        Assert.All(persisted, batch => Assert.Equal(4001, batch.Boundary?.ObservedMinSequence));
        Assert.All(persisted, batch => Assert.Equal(5010, batch.Boundary?.ObservedMaxSequence));
        Assert.All(persisted, batch => Assert.Equal(1010, batch.Boundary?.ObservedRowCount));

        // New process-equivalent: new store handle, new source, new engine; the source is still shortened.
        var secondLog = new W1Fix02QEventLog();
        var secondSource = new W1Fix03A05OracleProbeSource(5001, 5010);
        var secondSink = new W1Fix02QSink(secondLog);
        var secondStore = new SqliteStateStore(Db);
        var second = await new SyncEngineService([secondSource], secondSink, secondStore, progress: new W1Fix02QProgress(secondLog))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        var afterWatermark = await secondStore.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
        var afterOpen = await secondStore.GetOpenBatchesAsync(identity, default);
        var note = $"prior={prior}; restart probes={secondSource.ProbeCount}, puts={secondSink.StreamLoads.Count}, " +
                   $"open={afterOpen.Count}, refresh={secondSink.RefreshedMvs.Count}, " +
                   $"saved={afterWatermark?.LastSequence}, error={second.ErrorMessage}";

        Assert.False(second.Succeeded, note);
        Assert.Contains("mlog_log_purged_past_boundary", second.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        // Admission (EvaluateBeforeFull) blocks on the persisted 4001 baseline before any read or PUT.
        Assert.Equal(1, secondSource.ProbeCount);
        Assert.Equal(0, secondSource.FullSplitReads);
        Assert.Equal(0, secondSource.IncrementalReads);
        Assert.Equal(0, secondSource.AckCount);
        Assert.Equal(0, secondSink.StreamLoads.Count);
        Assert.Empty(secondSink.RefreshedMvs);
        Assert.Equal(3, afterOpen.Count);
        Assert.All(afterOpen, batch => Assert.Equal(BatchStage.Verified, batch.Stage));
        Assert.All(afterOpen, batch => Assert.Equal(4001, batch.Boundary?.ObservedMinSequence));
        Assert.Empty(await secondStore.GetPendingAsync(identity, default));
        Assert.DoesNotContain("progress:committed", secondLog.Snapshot());
        if (prior)
        {
            Assert.Equal(4000, afterWatermark?.LastSequence);
        }
        else
        {
            Assert.Null(afterWatermark);
        }

        Assert.Null(afterWatermark?.ObservedMinSequence);
        Assert.Null(afterWatermark?.ObservedRowCount);
    }

    [Fact]
    public async Task Restart_WithOldFormatBoundary_BlocksAsResumeCoverageUnproven()
    {
        var cfg = CreateMlogConfig(Db, initialSequence: 4000L);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;

        // First pass: the probe facts carry no observation baseline (the shape of a boundary written
        // before the Observed* fields existed), so the persisted open batches are old-format. The
        // post-PUT probe reports a missing sequence column to stop the run before commit.
        var firstLog = new W1Fix02QEventLog();
        var firstSource = new W1Fix02QSource(firstLog) { Facts = LegacyShapedFacts() };
        var firstSink = new W1Fix02QSink(firstLog) { OnPut = _ => firstSource.Facts = W1Fix06Facts.MissingSequence() };
        var firstStore = new SqliteStateStore(Db);
        var first = await new SyncEngineService([firstSource], firstSink, firstStore, progress: new W1Fix02QProgress(firstLog))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        Assert.False(first.Succeeded, first.ErrorMessage);
        Assert.Contains("mlog_sequence_column_missing", first.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, firstSource.ProbeCount);
        Assert.Equal(3, firstSink.StreamLoads.Count);
        Assert.Equal(3, (await firstStore.GetOpenBatchesAsync(identity, default)).Count);

        TestDatabase.Release(Db);
        var reopened = new SqliteStateStore(Db);
        var persisted = await reopened.GetOpenBatchesAsync(identity, default);
        Assert.Equal(3, persisted.Count);
        Assert.All(persisted, batch =>
        {
            Assert.Equal(4000, batch.Boundary?.LastSequence);
            Assert.Null(batch.Boundary?.ObservedMinSequence);
            Assert.Null(batch.Boundary?.ObservedMaxSequence);
            Assert.Null(batch.Boundary?.ObservedRowCount);
        });

        // Restart with a real Oracle probe that sees the shortened visible prefix 5001..5010.
        var secondLog = new W1Fix02QEventLog();
        var secondSource = new W1Fix03A05OracleProbeSource(5001, 5010);
        var secondSink = new W1Fix02QSink(secondLog);
        var secondStore = new SqliteStateStore(Db);
        var second = await new SyncEngineService([secondSource], secondSink, secondStore, progress: new W1Fix02QProgress(secondLog))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        var watermark = await secondStore.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
        var note = $"old-format resume; probes={secondSource.ProbeCount}, puts={secondSink.StreamLoads.Count}, " +
                   $"saved={watermark?.LastSequence}, error={second.ErrorMessage}";

        Assert.False(second.Succeeded, note);
        Assert.Contains("mlog_resume_coverage_unproven", second.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, secondSource.ProbeCount);
        Assert.Equal(0, secondSource.FullSplitReads);
        Assert.Equal(0, secondSource.IncrementalReads);
        Assert.Equal(0, secondSource.AckCount);
        Assert.Equal(0, secondSink.StreamLoads.Count);
        Assert.Empty(secondSink.RefreshedMvs);
        Assert.Equal(3, (await secondStore.GetOpenBatchesAsync(identity, default)).Count);
        Assert.Empty(await secondStore.GetPendingAsync(identity, default));
        Assert.Null(watermark);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_AfterCoverageRecovered_ReplaysVerifiedBatches_AndCommitsCleanCheckpoint(bool prior)
    {
        var cfg = CreateMlogConfig(Db, initialSequence: prior ? null : 4000L);
        var table = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, table).Identity;
        if (prior)
        {
            await SeedCheckpointAsync(identity);
        }

        var firstLog = new W1Fix02QEventLog();
        var firstSource = new W1Fix03A05OracleProbeSource(4001, 5010);
        var firstSink = new W1Fix02QSink(firstLog) { OnPut = _ => firstSource.SetRange(5001, 5010) };
        var firstStore = new SqliteStateStore(Db);
        var first = await new SyncEngineService([firstSource], firstSink, firstStore, progress: new W1Fix02QProgress(firstLog))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
        Assert.False(first.Succeeded, first.ErrorMessage);
        var labels = firstSink.StreamLoads.Select(load => load.Label).ToArray();
        Assert.Equal(3, labels.Length);

        TestDatabase.Release(Db);

        // The source is back to the admitted coverage (4001 still visible): the restart may close the
        // three already-verified batches WITHOUT sending them again.
        var secondLog = new W1Fix02QEventLog();
        var secondSource = new W1Fix03A05OracleProbeSource(4001, 5010);
        var secondSink = new W1Fix02QSink(secondLog);
        var secondStore = new SqliteStateStore(Db);
        var second = await new SyncEngineService([secondSource], secondSink, secondStore, progress: new W1Fix02QProgress(secondLog))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        var saved = await secondStore.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
        var note = $"prior={prior}; probes={secondSource.ProbeCount}, puts={secondSink.StreamLoads.Count}, " +
                   $"saved={saved?.LastSequence}, error={second.ErrorMessage}";

        Assert.True(second.Succeeded, note);
        Assert.Equal(2, secondSource.ProbeCount);
        Assert.Equal(0, secondSink.StreamLoads.Count);
        Assert.Equal(0, secondSource.AckCount);
        Assert.Empty(await secondStore.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await secondStore.GetPendingAsync(identity, default));
        Assert.Equal(4000, saved?.LastSequence);
        Assert.Null(saved?.ObservedMinSequence);
        Assert.Null(saved?.ObservedMaxSequence);
        Assert.Null(saved?.ObservedRowCount);
        var raw = await RawCheckpointJsonAsync(Db);
        Assert.NotNull(raw);
        Assert.DoesNotContain(nameof(SyncWatermark.ObservedMinSequence), raw!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SyncWatermark.ObservedMaxSequence), raw!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SyncWatermark.ObservedRowCount), raw!, StringComparison.Ordinal);
        Assert.Contains("dws_mes_order_wide", secondSink.RefreshedMvs);
        Assert.Contains("progress:committed", secondLog.Snapshot());
    }

    // ---------------------------------------------------------------------------- helpers

    private static LetheWakeConfig CreateMlogConfig(string db, long? initialSequence)
    {
        var cfg = W1Fix02QConfig.Mlog(db, initialSequence);
        var table = cfg.Tables.Single() with
        {
            SourceSchema = "MES",
            SourceTable = W1EFixtures.TableName,
            OracleMlogTable = W1EFixtures.MlogTableName
        };
        return cfg with { Tables = [table] };
    }

    private async Task SeedCheckpointAsync(PipelineIdentity identity)
    {
        var seed = new SqliteStateStore(Db);
        await seed.InitializeAsync(default);
        await seed.InitializeCheckpointAsync(identity, W1Fix06Facts.Checkpoint(4000), false, default);
    }

    /// <summary>Facts without the new observation fields, the shape persisted by pre-fix03 batches.</summary>
    private static SourceCapabilityFacts LegacyShapedFacts() => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            IsReadOnly = false,
            SafeVisibleCommitBoundaryUtc = W1Fix06Facts.ObservedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = null,
            MaxObservedSequence = null,
            SourceLogCleanupAllowed = true
        },
        BlockerCode = null
    };

    private static async Task<string?> RawCheckpointJsonAsync(string database)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 60
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT checkpoint FROM pipeline_versions WHERE active = 1 AND checkpoint IS NOT NULL LIMIT 1";
        return await command.ExecuteScalarAsync() as string;
    }
}

/// <summary>
/// W1 fix03 / 05 test double: the baseline in-memory full-scan fixture plus the optional
/// capability probe that runs the REAL OracleSourceCapabilityProbe against a synthetic query
/// result. Every probe builds a new query object so two observations are always independent.
/// </summary>
internal sealed class W1Fix03A05OracleProbeSource : SyncEngineServiceTests.FakeSourceAdapter, ISourceCapabilityProbe
{
    private long _minimumSequence;
    private long _maximumSequence;

    public W1Fix03A05OracleProbeSource(long minimumSequence, long maximumSequence)
    {
        if (maximumSequence < minimumSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumSequence));
        }

        _minimumSequence = minimumSequence;
        _maximumSequence = maximumSequence;
    }

    public int ProbeCount { get; private set; }

    public int FullSplitReads { get; private set; }

    public int IncrementalReads { get; private set; }

    public void SetRange(long minimumSequence, long maximumSequence)
    {
        if (maximumSequence < minimumSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumSequence));
        }

        Interlocked.Exchange(ref _minimumSequence, minimumSequence);
        Interlocked.Exchange(ref _maximumSequence, maximumSequence);
    }

    public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        ProbeCount++;
        var minimum = Volatile.Read(ref _minimumSequence);
        var maximum = Volatile.Read(ref _maximumSequence);
        return OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            W1EFixtures.UnitOracleQuery(
                minimumSequence: minimum,
                maximumSequence: maximum,
                rowCount: maximum - minimum + 1),
            table,
            ct);
    }

    public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        FullSplitReads++;
        await foreach (var row in base.ReadSplitAsync(connection, table, split, ct).WithCancellation(ct))
        {
            yield return row;
        }
    }

    public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark? watermark,
        [EnumeratorCancellation] CancellationToken ct)
    {
        IncrementalReads++;
        await foreach (var row in base.ReadIncrementalAsync(connection, table, watermark, ct).WithCancellation(ct))
        {
            yield return row;
        }
    }
}
