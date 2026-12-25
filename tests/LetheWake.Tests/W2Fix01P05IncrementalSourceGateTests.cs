using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W2 fix-01 / 05 · W2-S1 / P0: an incremental run with a capability-probing source must observe
/// the current source facts before the unified gate admits the first business read, watermark
/// initialization/import, PUT, acknowledgement or refresh, while the commit-time probe stays an
/// independent second observation. Sources without the optional probe and the MySQL UpdateTime
/// compatibility marker must not be rejected.
/// </summary>
public sealed class W2Fix01P05IncrementalSourceGateTests : IDisposable
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w2fix01-p05-");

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

    private static async Task<SqliteStateStore> SeedCheckpointAsync(
        string db, PipelineIdentity identity, long sequence)
    {
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);
        await store.InitializeCheckpointAsync(identity, W1Fix06Facts.Checkpoint(sequence), false, default);
        return store;
    }

    [Fact]
    public async Task DirectRun_IncrementalMissingSequence_BlocksBeforeFirstReadAndPut_ExistingWatermarkKept()
    {
        var db = NewDb();
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 9000);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [9001]
            };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);

            // Deliberately NO PreflightAsync before the run: the execution point itself must probe.
            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var events = log.Snapshot();
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Equal("mlog_sequence_column_missing", report.ErrorMessage);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.FullSplitReads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(9000L, saved?.LastSequence);
            Assert.Equal(new[] { "probe" }, events);
            Assert.Equal(-1, log.FirstIndex("incremental-read"));
            Assert.Equal(-1, log.FirstIndex("put"));
            Assert.Equal(-1, log.FirstIndex("ack"));
            Assert.Equal(-1, log.FirstIndex("refresh"));
            Assert.Equal(-1, log.LastIndex("progress:committed"));

            // The read-only preflight reaches the same primary blocker for the same operation.
            var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncIncremental, default);
            Assert.True(preflight.IsBlocked);
            Assert.Equal("mlog_sequence_column_missing", preflight.PrimaryBlockerCode);
            Assert.Equal(preflight.PrimaryBlockerCode, report.ErrorMessage);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task IncrementalMissingSequence_WithoutWatermark_FromSequence_NeverWritesInitialWatermark()
    {
        var db = NewDb();
        try
        {
            var baseConfig = W1Fix02QConfig.Mlog(db, initialSequence: null);
            var table = baseConfig.Tables.Single() with
            {
                Initialization = InitializationMode.FromSequence,
                InitialSequence = 9000,
                InitialTime = null
            };
            var config = baseConfig with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [9001]
            };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);
            var watermark = await store.GetWatermarkAsync(config.ProjectName, table.Name, default);

            Assert.False(report.Succeeded);
            Assert.Equal("mlog_sequence_column_missing", report.ErrorMessage);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Null(saved);
            Assert.Null(watermark);
            Assert.Equal(new[] { "probe" }, log.Snapshot());
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task IncrementalPermissionDenied_WithoutWatermark_FromTime_NeverWritesInitialWatermark()
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch,
                IncrementalStrategy = IncrementalStrategy.UpdateTime,
                UpdateTimeColumn = "UPDATE_TIME"
            };
            var config = initial with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.PermissionDenied() };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);
            var watermark = await store.GetWatermarkAsync(config.ProjectName, table.Name, default);

            Assert.False(report.Succeeded);
            Assert.Contains("source_permission_denied", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Null(saved);
            Assert.Null(watermark);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task SchedulerDaemonIncrementalEntry_MissingSequence_BlocksWithZeroReadsPutsAndUnchangedWatermark()
    {
        // This tree has no separate TableScheduler type. Read-only inspection of the host shows the one
        // timed entry point: CLI `daemon` RunDaemonAsync -> RunSyncAsync(..., SyncMode.Incremental, ...)
        // -> ISyncEngineService.RunTableSyncAsync(config, table, SyncMode.Incremental, ct)
        // (src/LetheWake.Host.Cli/Program.cs:137-139, 358-380, 513-555). Web queued sync-inc has the same
        // RunTableSyncAsync sink (src/LetheWake.Host.Web/Program.cs:640-654, 841-853). Exercise the
        // interface entry the scheduler invokes.
        var db = NewDb();
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 9000);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [9001]
            };
            var sink = new W1Fix02QSink(log);
            ISyncEngineService engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Equal("mlog_sequence_column_missing", report.ErrorMessage);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(9000L, saved?.LastSequence);
            Assert.Equal(new[] { "probe" }, log.Snapshot());
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_CapabilityLostAfterAdmission_CommitTimeProbeBlocksWatermarkAdvance()
    {
        var db = NewDb();
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 9000);
            var log = new W1Fix02QEventLog();
            W1Fix02QSource? source = null;
            source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.KnownSafeStart(),
                IncrementalSequences = [9001],
                OnProbe = probe =>
                {
                    if (probe == 2)
                    {
                        // The source loses its MLOG sequence column only after the first admission
                        // allowed the reads and the writes.
                        source!.Facts = W1Fix02QFacts.MissingSequence();
                    }

                    return Task.CompletedTask;
                }
            };
            var sink = new W1Fix02QSink(log);
            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(2, source.ProbeCount);
            Assert.True(source.IncrementalReads > 0);
            Assert.True(sink.StreamLoads.Count > 0);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(9000L, saved?.LastSequence);
            var events = log.Snapshot();
            Assert.Equal(2, events.Count(entry => entry == "probe"));
            Assert.True(log.FirstIndex("probe") < log.FirstIndex("incremental-read"));
            Assert.True(log.LastIndex("put") < log.LastIndex("probe"));
            Assert.Equal(-1, log.LastIndex("progress:committed"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_MlogHealthy_ProbesBeforeReadAndAgainBeforeCommit_AdvancesTo9001()
    {
        var db = NewDb();
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 9000);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.KnownSafeStart(),
                IncrementalSequences = [9001]
            };
            var sink = new W1Fix02QSink(log);
            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(1, source.IncrementalReads);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.Equal(9001L, saved?.LastSequence);
            Assert.Equal(2, log.Count("probe"));
            Assert.Equal("probe", log.Snapshot()[0]);
            Assert.True(log.FirstIndex("probe") < log.FirstIndex("incremental-read"));
            Assert.True(log.FirstIndex("incremental-read") < log.FirstIndex("put"));
            Assert.True(log.LastIndex("put") < log.LastIndex("probe"));
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_UpdateTimeWithMySqlCapabilityMarker_IsCompatibleAndNotBlocked()
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            var source = new W1Fix06ProbeSource
            {
                Facts = SourceCapabilityFacts.Unknown with { BlockerCode = "mysql_capability_facts_unavailable" }
            };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var checkpoint = await store.GetCheckpointAsync(TablePlan.Create(config, table).Identity, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, source.ProbeCount);
            Assert.True(source.IncrementalReads > 0);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.NotNull(checkpoint);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), checkpoint!.LastUpdateTime);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_UpdateTimeOracleHealthyTimeBoundary_IsNotBlocked()
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var checkpoint = await store.GetCheckpointAsync(TablePlan.Create(config, table).Identity, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, source.ProbeCount);
            Assert.True(source.IncrementalReads > 0);
            Assert.NotNull(checkpoint);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), checkpoint!.LastUpdateTime);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("future")]
    public async Task Incremental_UpdateTimeOracleUnsafeTimeBoundary_BlocksBeforeFirstReadAndInitialWatermark(
        string defect)
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var healthy = W1Fix06Facts.KnownSafeStart();
            var facts = defect == "permission"
                ? healthy with
                {
                    TimeBoundary = healthy.TimeBoundary with { PermissionDenied = true },
                    BlockerCode = "permission_denied"
                }
                : healthy with
                {
                    TimeBoundary = healthy.TimeBoundary with { FutureTimestampObserved = true }
                };
            var expected = defect == "permission" ? "source_permission_denied" : "source_time_in_future";
            var source = new W1Fix06ProbeSource { Facts = facts };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Contains(expected, report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Null(saved);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_LegacySourceWithoutCapabilityProbe_StillCompletes()
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            // The baseline FakeSourceAdapter implements no ISourceCapabilityProbe at all.
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var checkpoint = await store.GetCheckpointAsync(TablePlan.Create(config, table).Identity, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.True(source.AckCount > 0);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.NotNull(checkpoint);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), checkpoint!.LastUpdateTime);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task IncrementalMissingSequence_WithLegacyWatermark_BlocksWithoutImportingItIntoNewIdentity()
    {
        var db = NewDb();
        try
        {
            var baseConfig = W1Fix02QConfig.Mlog(db, initialSequence: null);
            var baseTable = baseConfig.Tables.Single();
            var legacy = new SyncWatermark(null, 8900, DateTimeOffset.UtcNow.AddDays(-3));
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            await store.SaveWatermarkAsync(baseConfig.ProjectName, baseTable.Name, legacy, default);
            var mappingHash = TablePlan.Create(baseConfig, baseTable).MappingHash;
            var table = baseTable with { LegacyMappingHash = mappingHash };
            var config = baseConfig with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [9001]
            };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);

            // The legacy row exists and the mapping is attested, but the source gate must block
            // before the new identity's checkpoint is initialized/imported.
            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Equal("mlog_sequence_column_missing", report.ErrorMessage);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Null(saved);
            Assert.Equal(legacy, await store.GetLegacyCheckpointAsync(config.ProjectName, table.Name, default));
            Assert.Equal(new[] { "probe" }, log.Snapshot());
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_HealthyProbe_WithOpenDispatchedBatch_StillRechecksOnceWithoutResend()
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            var identity = ExecutionBindingFactory.Bind(config, table).Identity;
            var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
            var sink = new RecoveryLookupSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            var failed = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.False(failed.Succeeded);
            var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
            Assert.NotEqual(BatchStage.Verified, open.Stage);
            var probesBeforeSecondRun = source.ProbeCount;
            Assert.True(probesBeforeSecondRun >= 1);

            // A read-only label lookup proves the ambiguous batch. The recovery bridge must still
            // verify it (zero resend, zero PUT) with the healthy admission facts observed above.
            sink.Lookup = new StreamLoadResult("", "VISIBLE", 2, 0, 0, null, LoadState.Visible);
            var recovered = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            Assert.True(recovered.Succeeded, recovered.ErrorMessage);
            Assert.True(source.ProbeCount > probesBeforeSecondRun);
            Assert.Equal(1, sink.Sends);   // the ambiguous original PUT is never re-sent
            Assert.Equal(1, sink.Queries); // exactly one read-only recheck through the sink
            Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
            Assert.NotNull(await store.GetCheckpointAsync(identity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task ReadOnly_RecoveryVerifyAndInspectReadOnly_WithMissingSequenceAndOpenBatch_AreNotBlocked()
    {
        var db = NewDb();
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var table = config.Tables.Single();
            var binding = ExecutionBindingFactory.Bind(config, table);
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var open = new TransferBatch(
                "lw_p05_open", "run-p05", SyncMode.Incremental, "incremental", 0, Digest, 1, null, null,
                BatchStage.Dispatched)
            {
                LayoutHash = "layout-p05"
            };
            await store.RecordBatchAsync(binding.Identity, open, default);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.MissingSequence() };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);

            var verify = await engine.PreflightAsync(config, table, PreflightOperation.RecoveryVerify, default);
            Assert.False(verify.IsBlocked);
            Assert.Contains("recovery_verify", verify.AllowedActions);
            var inspect = await engine.PreflightAsync(config, table, PreflightOperation.InspectReadOnly, default);
            Assert.False(inspect.IsBlocked);

            Assert.Equal(0, source.IncrementalReads);
            Assert.Equal(0, source.FullSplitReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(1, (await store.GetOpenBatchesAsync(binding.Identity, default)).Count);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_AdmissionProbeThrows_AbortsWithoutBusinessReadOrPut()
    {
        var db = NewDb();
        try
        {
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var source = new ThrowingProbeSource
            {
                Failure = new InvalidOperationException("source_permission_denied")
            };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            Assert.False(report.Succeeded);
            Assert.Contains("source_permission_denied", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Null(await store.GetCheckpointAsync(identity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task Incremental_AdmissionProbeCallerCancellation_IsRethrownWithNoBusinessSideEffects()
    {
        var db = NewDb();
        try
        {
            using var cts = new CancellationTokenSource();
            var initial = CreateConfig(db);
            var table = initial.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            var config = initial with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var source = new ThrowingProbeSource
            {
                OnProbe = () => cts.Cancel(),
                Failure = new OperationCanceledException()
            };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => engine.RunTableSyncAsync(config, table, SyncMode.Incremental, cts.Token));

            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Null(await store.GetCheckpointAsync(identity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    private sealed class ThrowingProbeSource : FakeSourceAdapter, ISourceCapabilityProbe
    {
        public int ProbeCount { get; private set; }
        public int IncrementalReads { get; private set; }
        public Exception? Failure { get; init; }
        public Action? OnProbe { get; init; }

        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            CancellationToken ct)
        {
            ProbeCount++;
            OnProbe?.Invoke();
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.FromResult(SourceCapabilityFacts.Unknown);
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

    /// <summary>Publish-timeout then read-only lookup sink; no Stream Load resend is allowed.</summary>
    private sealed class RecoveryLookupSink : FakeDorisSink, IDorisRecovery
    {
        public StreamLoadResult Lookup { get; set; } =
            new("", "UNKNOWN", null, null, 0, "load_query_unavailable");

        public int Sends { get; private set; }
        public int Queries { get; private set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            ReadOnlyMemory<byte> payload,
            string label,
            CompressionKind compression,
            string? temporaryPartitionName,
            CancellationToken ct)
        {
            Sends++;
            return Task.FromResult(new StreamLoadResult(label, "Publish Timeout", 2, 0, payload.Length, null));
        }

        public Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct)
        {
            Queries++;
            return Task.FromResult(Lookup with { Label = label });
        }
    }
}
