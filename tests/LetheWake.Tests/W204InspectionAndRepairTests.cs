using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W2-04 (main line R): real temporary SQLite + real engine proofs for read-only inspection,
/// partition rebuild and recovery. The same ledger gate that protects a sync write must protect
/// every temporary-partition allocation, upload, replace, refresh and cleanup, while read-only
/// reconciliation always reports truthfully and never mutates the target or the sync watermark.
/// </summary>
public sealed class W204InspectionAndRepairTests : IDisposable
{
    private const string Digest = "w204-digest-0123456789abcdef";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w204-");

    private string Db => Path.Combine(_directory.FullName, "state.db");
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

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

    // ----- fixture -------------------------------------------------------------------------------

    private LetheWakeConfig NewConfig()
    {
        var config = CreateConfig(Db);
        var table = config.Tables.Single() with { BatchRowCount = 100 };
        return config with
        {
            Tables = [table],
            // One partition day in the hot window: the fake source/sink report exactly ToDay.
            Inspection = config.Inspection with { HotWindowDays = 1 }
        };
    }

    private async Task<SqliteStateStore> NewStoreAsync()
    {
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        return store;
    }

    private static ExecutionPlanBinding BindingFor(LetheWakeConfig config, TableSyncConfig table) =>
        ExecutionBindingFactory.CreateContext(config, table).Binding;

    private static TransferBatch PendingBatch(string label, string? temporaryPartition = null,
        BatchStage stage = BatchStage.Dispatched, long expectedRows = 1) =>
        new(label, "w204-run", SyncMode.Full, "w204-split", 0, Digest, expectedRows, temporaryPartition, null, stage);

    private static BatchRowCounts RowCounts(long rows) => new()
    {
        LoadedRows = rows, FilteredRows = 0, TotalRows = rows, UnselectedRows = 0
    };

    private static BatchEvidence EvidenceFor(ExecutionPlanBinding binding, TransferBatch batch,
        string remoteState, BatchRowCounts? rows, int attempt = 1)
    {
        var target = binding.ExpectedTarget;
        return new BatchEvidence
        {
            ProjectName = binding.Identity.ProjectName,
            PipelineId = binding.Identity.PipelineId,
            MappingHash = binding.Identity.MappingHash,
            TargetKey = binding.Identity.TargetKey,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            Label = batch.Label,
            Digest = batch.Digest,
            Range = new BatchRange
            {
                Split = batch.Split,
                Ordinal = batch.Ordinal,
                ExpectedRows = batch.ExpectedRows,
                SourceRowEnd = batch.SourceRowEnd,
                Through = batch.Through,
                Boundary = batch.Boundary,
                TemporaryPartition = batch.TemporaryPartition
            },
            Attempt = attempt,
            Stage = BatchEvidenceStage.Observed,
            Source = BatchEvidenceSource.LoadStateQuery,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            RemoteState = remoteState,
            TransactionId = "w204-txn-1",
            Rows = rows
        };
    }

    private static async Task CommitEvidenceAsync(SqliteStateStore store, ExecutionPlanBinding binding,
        TransferBatch batch, string remoteState, BatchRowCounts? rows, string observationId,
        BatchStage stage = BatchStage.Dispatched)
    {
        var commit = new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = batch with { Stage = stage },
            Evidence = EvidenceFor(binding, batch, remoteState, rows),
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = 0,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(batch.Label, 1, observationId)
        };
        var result = await store.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
    }

    private static PendingOperation PendingRepair(string id, string temporaryPartition, DateOnly day) =>
        new(id, OperationKind.Repair, temporaryPartition, OperationState.Replacing, Day: day,
            Expected: new PartitionFingerprint(day, 100, 1000m), DefinitionHash: "refresh",
            SubmittedAt: DateTimeOffset.UtcNow);

    private static Task SaveRepairAsync(SqliteStateStore store, PipelineIdentity identity, string id,
        string temporaryPartition, DateOnly day) =>
        store.SaveOperationAsync(identity, PendingRepair(id, temporaryPartition, day), default);

    private static void AssertNoTargetWrites(FakeDorisSink sink)
    {
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
    }

    private static PartitionFingerprint ExpectedFingerprint => new(Today, 100, 1000m);
    private static PartitionFingerprint OriginalFingerprint => new(Today, 99, 990m);

    // ----- R1–R8: the measured first failures before fix -----------------------------------------

    [Fact]
    public async Task R1_FormalDispatched_ReadOnlyInspectionStillReports_WithoutTargetOrWatermarkChange()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        await store.RecordBatchAsync(identity, PendingBatch("w204-r1-formal"), default);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.False(report.Skipped);
        Assert.NotEmpty(report.Mismatches);
        Assert.Empty(report.HealedPartitions);
        Assert.Empty(report.VerifiedPartitions ?? []);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, open.Stage);
        Assert.Null(open.TemporaryPartition);
        Assert.Empty(await store.GetPendingAsync(identity, default));
    }

    [Fact]
    public async Task R2_FormalDispatched_AutoHeal_BlocksBeforeAnyTempWriteOrReplace()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        await store.RecordBatchAsync(identity, PendingBatch("w204-r2-formal-auto"), default);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, report.ErrorMessage);
        // Historical machine code kept as detail for existing callers (Contains contract).
        Assert.Contains(RecoveryOperationGateCodes.ResumeSyncBeforeRepair, report.ErrorMessage);
        Assert.Empty(report.HealedPartitions);
        Assert.Empty(report.VerifiedPartitions ?? []);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, Assert.Single(await store.GetOpenBatchesAsync(identity, default)).Stage);
        Assert.Empty(await store.GetPendingAsync(identity, default));
    }

    [Fact]
    public async Task R3_FormalDispatched_ManualRebuild_BlocksBeforeAnyTempWriteOrReplace()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        await store.RecordBatchAsync(identity, PendingBatch("w204-r3-formal-rebuild"), default);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, report.ErrorMessage);
        Assert.Contains(RecoveryOperationGateCodes.ResumeSyncBeforeRepair, report.ErrorMessage);
        Assert.Equal(0, report.RowsLoaded);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, Assert.Single(await store.GetOpenBatchesAsync(identity, default)).Stage);
        Assert.Empty(await store.GetPendingAsync(identity, default));
    }

    [Fact]
    public async Task R4_TempDispatched_ReadOnlyInspectionStillReports_WithoutTargetOrWatermarkChange()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        const string temp = "tp_w204_r4_pending";
        await store.RecordBatchAsync(identity, PendingBatch("w204-r4-temp", temp), default);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(report.Mismatches);
        Assert.Empty(report.HealedPartitions);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, open.Stage);
        Assert.Equal(temp, open.TemporaryPartition);
        Assert.Empty(await store.GetPendingAsync(identity, default));
    }

    [Fact]
    public async Task R5_TempDispatched_AutoHeal_BlockedWithZeroWriteReplaceRefresh()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        const string temp = "tp_w204_r5_pending";
        await store.RecordBatchAsync(identity, PendingBatch("w204-r5-temp-auto", temp), default);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, report.ErrorMessage);
        Assert.Empty(report.HealedPartitions);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Empty(await store.GetPendingAsync(identity, default));
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, open.Stage);
        Assert.Equal(temp, open.TemporaryPartition);
    }

    [Fact]
    public async Task R6_TempDispatched_ManualRebuild_BlockedWithZeroWriteReplaceRefresh()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        const string temp = "tp_w204_r6_pending";
        await store.RecordBatchAsync(identity, PendingBatch("w204-r6-temp-rebuild", temp), default);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, report.ErrorMessage);
        Assert.Equal(0, report.RowsLoaded);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Empty(await store.GetPendingAsync(identity, default));
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, open.Stage);
        Assert.Equal(temp, open.TemporaryPartition);
    }

    [Fact]
    public async Task R7_PendingRepairWithDispatchedTemporaryBatch_RecoveryBlocksWithoutReplaceOrRefresh()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        const string temp = "tp_w204_r7_pending";
        await store.RecordBatchAsync(identity, PendingBatch("w204-r7-temp", temp), default);
        await SaveRepairAsync(store, identity, "w204-r7-op", temp, Today);
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, report.ErrorMessage);
        Assert.Equal(0, report.RowsLoaded);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        var pending = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Repair, pending.Kind);
        Assert.Equal(OperationState.Replacing, pending.State);
        Assert.Equal(temp, pending.Name);
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Dispatched, open.Stage);
        Assert.Equal(temp, open.TemporaryPartition);
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));

        // The same pending Repair + unresolved staged batch also blocks the automatic-heal entry.
        var automatic = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
        Assert.False(automatic.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, automatic.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(identity, default));
    }

    [Fact]
    public async Task R8_OtherMappingDispatchedOnSameTarget_ReadOnlyStillReports_HealAndRebuildBlocked()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var other = identity with { MappingHash = "w204-other-mapping-hash" };
        await store.RecordBatchAsync(other, PendingBatch("w204-r8-other-mapping"), default);
        Assert.True(await store.HasIncompatibleWorkAsync(identity, default));
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var readOnly = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);

        Assert.True(readOnly.Succeeded, readOnly.ErrorMessage);
        Assert.False(readOnly.Skipped);
        Assert.NotEmpty(readOnly.Mismatches);
        Assert.Empty(readOnly.HealedPartitions);
        Assert.Empty(readOnly.VerifiedPartitions ?? []);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(other, default));
        Assert.True(await store.HasIncompatibleWorkAsync(identity, default));

        var automatic = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
        Assert.False(automatic.Succeeded);
        Assert.Contains("mapping_has_unfinished_work", automatic.ErrorMessage);
        AssertNoTargetWrites(sink);

        var manual = await engine.RebuildPartitionAsync(config, table, Today, default);
        Assert.False(manual.Succeeded);
        Assert.Contains("mapping_has_unfinished_work", manual.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(other, default));
    }

    [Fact]
    public async Task VisibleCountsMissingFormalAndTemporaryLabels_ReadOnlyReports_DangerousRepairBlocked()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var binding = BindingFor(config, table);
        var identity = binding.Identity;
        var formal = PendingBatch("w204-visible-formal", null);
        const string temp = "tp_w204_visible_missing";
        var staged = PendingBatch("w204-visible-temp", temp);
        await CommitEvidenceAsync(store, binding, formal, "VISIBLE", rows: null, "w204-visible-formal-missing");
        await CommitEvidenceAsync(store, binding, staged, "VISIBLE", rows: null, "w204-visible-temp-missing");
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var readOnly = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);

        Assert.True(readOnly.Succeeded, readOnly.ErrorMessage);
        Assert.NotEmpty(readOnly.Mismatches);
        Assert.Empty(readOnly.HealedPartitions);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Equal(2, (await store.GetOpenBatchesAsync(identity, default)).Count);

        var automatic = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
        Assert.False(automatic.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.VisibleRowMismatch, automatic.ErrorMessage);
        AssertNoTargetWrites(sink);

        var manual = await engine.RebuildPartitionAsync(config, table, Today, default);
        Assert.False(manual.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.VisibleRowMismatch, manual.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Equal(2, (await store.GetOpenBatchesAsync(identity, default)).Count);
        Assert.Empty(await store.GetPendingAsync(identity, default));
    }

    [Fact]
    public async Task Recovery_WithVisibleCountsMissingOwnTemporaryBatch_BlocksReplaceAndRefresh()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var binding = BindingFor(config, table);
        var identity = binding.Identity;
        const string temp = "tp_w204_recover_visible_missing";
        await SaveRepairAsync(store, identity, "w204-recover-visible-op", temp, Today);
        await CommitEvidenceAsync(store, binding, PendingBatch("w204-recover-visible-batch", temp),
            "VISIBLE", rows: null, "w204-recover-visible-missing", BatchStage.Verified);
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        sink.AddTemporary(temp);
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.VisibleRowMismatch, report.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Empty(sink.Dropped);
        Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(OperationState.Replacing, Assert.Single(await store.GetPendingAsync(identity, default)).State);
    }

    // ----- clean repairs: the operation's own verified staged batch is owned, never self-locks --

    [Fact]
    public async Task CleanManualRebuild_Succeeds_ReplacesOnceAndOwnVerifiedStagedBatchDoesNotSelfLock()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(100, report.RowsRead);
        Assert.Equal(100, report.RowsLoaded);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        var proof = Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
        Assert.Equal(Today, proof.Day);
        Assert.Equal(identity.PipelineId, proof.PipelineId);
        Assert.Equal(identity.MappingHash, proof.MappingHash);
        Assert.Equal(identity.TargetKey, proof.TargetKey);
        Assert.Equal(report.FinishedAtUtc.ToUniversalTime(), proof.VerifiedAtUtc);

        var clean = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);
        Assert.True(clean.Succeeded, clean.ErrorMessage);
        Assert.Empty(clean.Mismatches);
        Assert.Empty(clean.HealedPartitions);
        Assert.Single(sink.ReplacedPartitions);
    }

    [Fact]
    public async Task CleanAutoHealInspection_Succeeds_AndCountsOnlyTheActuallyHealedPartition()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(Today, Assert.Single(report.Mismatches).PartitionDay);
        Assert.Equal(Today, Assert.Single(report.HealedPartitions));
        Assert.Equal(Today, Assert.Single(report.VerifiedPartitions ?? []));
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));

        var clean = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);
        Assert.True(clean.Succeeded, clean.ErrorMessage);
        Assert.Empty(clean.Mismatches);
        Assert.Empty(clean.HealedPartitions);
        Assert.Empty(clean.VerifiedPartitions ?? []);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Single(sink.RefreshedMvs);
    }

    [Fact]
    public async Task ColdCursor_IsNotAdvancedWhenHealIsBlockedAfterTheColdRangeSucceeded()
    {
        var baseConfig = NewConfig();
        var config = baseConfig with
        {
            Inspection = baseConfig.Inspection with
            {
                HotWindowDays = 1, ColdStartDay = Today.AddDays(-3), ColdDaysPerRun = 2
            }
        };
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        const string temp = "tp_w204_cold_cursor_pending";
        await store.RecordBatchAsync(identity, PendingBatch("w204-cold-cursor-temp", temp), default);
        var sink = new FakeDorisSink();
        // The cold range ends at Today-2 and its formal fingerprint already matches the source:
        // the cold InspectRange completes (and would have advanced the cursor before W2-04).
        sink.ReplacedPartitions.Add((Today.AddDays(-2), "w204-preexisting-cold-match"));
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.UnresolvedBatches, report.ErrorMessage);
        Assert.NotNull(report.ColdReport);
        Assert.True(report.ColdReport!.Succeeded);
        Assert.Empty(report.ColdReport.HealedPartitions);
        // The hot-range heal was blocked, so the cold cursor must remain untouched.
        Assert.Null(await store.GetColdCursorAsync(identity, default));
        Assert.Empty(report.HealedPartitions);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Equal(BatchStage.Dispatched,
            Assert.Single(await store.GetOpenBatchesAsync(identity, default)).Stage);
    }

    // ----- restart recovery --------------------------------------------------------------

    [Fact]
    public async Task Recover_OwnVerifiedTemporaryOperation_IsAllowedWithoutSelfLockAndIsNotANewWrite()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var binding = BindingFor(config, table);
        var identity = binding.Identity;
        const string temp = "tp_w204_owned_recover";
        await SaveRepairAsync(store, identity, "w204-owned-op", temp, Today);
        await CommitEvidenceAsync(store, binding,
            PendingBatch("w204-owned-batch", temp, BatchStage.Verified), "VISIBLE", RowCounts(1),
            "w204-owned-evidence", BatchStage.Verified);
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        sink.AddTemporary(temp);
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(0, report.RowsRead);
        Assert.Equal(0, report.RowsLoaded);
        Assert.Equal(0, report.BatchesSent);
        Assert.Empty(sink.StreamLoads);
        Assert.Equal(temp, Assert.Single(sink.ReplacedPartitions).TempPartition);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(sink.Dropped);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Fact]
    public async Task Recover_UnknownTemporaryExistence_BlocksWithPartitionOutcomeUnknownAndPreservesSite()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var binding = BindingFor(config, table);
        var identity = binding.Identity;
        const string temp = "tp_w204_exists_unknown";
        await SaveRepairAsync(store, identity, "w204-unknown-op", temp, Today);
        await CommitEvidenceAsync(store, binding,
            PendingBatch("w204-unknown-batch", temp, BatchStage.Verified), "VISIBLE", RowCounts(1),
            "w204-unknown-evidence", BatchStage.Verified);
        var sink = new NamedSink
        {
            Staged = ExpectedFingerprint, Formal = OriginalFingerprint, ExistsUnknown = true
        };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains("partition_outcome_unknown", report.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Empty(sink.Dropped);
        Assert.Equal("w204-unknown-op", Assert.Single(await store.GetPendingAsync(identity, default)).Id);
        Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Fact]
    public async Task Recover_AfterReplaceReplyWasLost_ReconcilesWithoutSecondReplaceOrUpload()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new NamedSink
        {
            Staged = ExpectedFingerprint, Formal = OriginalFingerprint, LoseReplaceReply = true
        };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var failed = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(failed.Succeeded);
        Assert.Contains("lost_swap_reply", failed.ErrorMessage);
        Assert.Single(sink.ReplacedPartitions);
        var loadsBefore = sink.StreamLoads.Count;
        Assert.True(loadsBefore > 0);
        var pending = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Repair, pending.Kind);
        Assert.Equal(OperationState.Replacing, pending.State);
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Verified, open.Stage);
        Assert.Equal(pending.Name, open.TemporaryPartition);
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
        Assert.Empty(sink.RefreshedMvs);

        sink.LoseReplaceReply = false;
        var restarted = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var recovered = await restarted.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(0, recovered.RowsLoaded);
        Assert.Equal(0, recovered.RowsRead);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(sink.Dropped);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Fact]
    public async Task Recover_SurvivingTemporaryAfterInterruptedBeforeReplace_RevalidatesThenReplacesOnce()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new NamedSink
        {
            Staged = ExpectedFingerprint, Formal = OriginalFingerprint, ThrowBeforeReplace = true
        };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var failed = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(failed.Succeeded);
        Assert.Contains("swap_not_sent", failed.ErrorMessage);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        var loadsBefore = sink.StreamLoads.Count;
        var pending = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Repair, pending.Kind);
        Assert.True(sink.HasTemporary(pending.Name));
        Assert.Equal(BatchStage.Verified, Assert.Single(await store.GetOpenBatchesAsync(identity, default)).Stage);

        sink.ThrowBeforeReplace = false;
        var restarted = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var recovered = await restarted.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(0, recovered.RowsLoaded);
        Assert.Equal(0, recovered.RowsRead);
        var replaced = Assert.Single(sink.ReplacedPartitions);
        Assert.Equal(pending.Name, replaced.TempPartition);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Fact]
    public async Task Recover_RefreshWasPendingWhenProcessRestarted_IsIdempotentAndDropsNothing()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new NamedSink
        {
            Staged = ExpectedFingerprint, Formal = OriginalFingerprint, FailRefresh = true
        };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var failed = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(failed.Succeeded);
        Assert.Contains("pending_operation_failed", failed.ErrorMessage);
        Assert.Single(sink.ReplacedPartitions);
        var loadsBefore = sink.StreamLoads.Count;
        var pending = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Refresh, pending.Kind);
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));

        sink.FailRefresh = false;
        var restarted = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var recovered = await restarted.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Empty(recovered.Mismatches);
        Assert.Empty(recovered.HealedPartitions);
        Assert.Empty(recovered.VerifiedPartitions ?? []);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Equal(1, sink.RefreshedMvs.Count);
        Assert.Empty(sink.Dropped);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
    }

    // ----- cleanup ownership: only a proven, own verified temp may be dropped ---------------------

    [Fact]
    public async Task Cleanup_WithAnotherVerifiedTemporaryBatchOnSameIdentity_IsBlockedAndDropsNothing()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var binding = BindingFor(config, table);
        var identity = binding.Identity;
        const string neighbor = "tp_w204_neighbor_owned_elsewhere";
        await store.SaveOperationAsync(identity,
            new PendingOperation("w204-cleanup-blocked", OperationKind.Cleanup, "tp_w204_cleanup_ours", Day: Today),
            default);
        await CommitEvidenceAsync(store, binding,
            PendingBatch("w204-neighbor-batch", neighbor, BatchStage.Verified), "VISIBLE", RowCounts(1),
            "w204-neighbor-evidence", BatchStage.Verified);
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        sink.AddTemporary("tp_w204_cleanup_ours");
        sink.AddTemporary(neighbor);
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.PendingOperationConflict, report.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Empty(sink.Dropped);
        Assert.True(sink.HasTemporary("tp_w204_cleanup_ours"));
        Assert.True(sink.HasTemporary(neighbor));
        var pending = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Cleanup, pending.Kind);
        Assert.Equal("w204-cleanup-blocked", pending.Id);
        Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Null(await store.GetCheckpointAsync(identity, default));
    }

    [Fact]
    public async Task Cleanup_OwnVerifiedTemporaryOperation_IsAllowedThenANewRepairRuns()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var binding = BindingFor(config, table);
        var identity = binding.Identity;
        const string oldTemp = "tp_w204_cleanup_own_verified";
        await store.SaveOperationAsync(identity,
            new PendingOperation("w204-cleanup-own", OperationKind.Cleanup, oldTemp, Day: Today), default);
        await CommitEvidenceAsync(store, binding,
            PendingBatch("w204-cleanup-own-batch", oldTemp, BatchStage.Verified), "VISIBLE", RowCounts(1),
            "w204-cleanup-own-evidence", BatchStage.Verified);
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        sink.AddTemporary(oldTemp);
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(100, report.RowsLoaded);
        Assert.Contains(oldTemp, sink.Dropped);
        Assert.False(sink.HasTemporary(oldTemp));
        var replaced = Assert.Single(sink.ReplacedPartitions);
        Assert.NotEqual(oldTemp, replaced.TempPartition);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    // ----- frozen binding, unpartitioned skip, diagnostic status separation -----------------------

    [Fact]
    public async Task StaleCallerTable_IsRejectedByFrozenBinding_WithNoTargetWriteOrWatermarkChange()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        var stale = table with { TargetTable = "ods_w204_stale_override" };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var inspection = await engine.RunInspectionAsync(config, stale, autoHealOverride: false, default);

        Assert.False(inspection.Succeeded);
        Assert.Contains("execution_binding_stale_table", inspection.ErrorMessage);
        Assert.Empty(inspection.HealedPartitions);
        AssertNoTargetWrites(sink);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await store.GetPendingAsync(identity, default));

        var rebuild = await engine.RebuildPartitionAsync(config, stale, Today, default);

        Assert.False(rebuild.Succeeded);
        Assert.Contains("execution_binding_stale_table", rebuild.ErrorMessage);
        AssertNoTargetWrites(sink);
        Assert.Empty(sink.Dropped);
        Assert.Null(await store.GetCheckpointAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Fact]
    public async Task RuntimeOnlyParameterDifference_IsAcceptedByFrozenBinding_AndReadOnlyStillReports()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        var tuned = table with { BatchRowCount = 50 };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, tuned, autoHealOverride: false, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(report.Mismatches);
        Assert.Empty(report.HealedPartitions);
        AssertNoTargetWrites(sink);
    }

    [Fact]
    public async Task UnpartitionedDimension_ClearedPartitionColumn_StillReturnsSkippedAndWritesNothing()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var sink = new NamedSink { Staged = ExpectedFingerprint, Formal = OriginalFingerprint };
        var unpartitioned = table with { PartitionColumn = null };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        // Historical no-op shape: the caller only cleared PartitionColumn on an otherwise equal table.
        var report = await engine.RunInspectionAsync(config, unpartitioned, autoHealOverride: true, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.True(report.Skipped);
        Assert.Empty(report.Mismatches);
        Assert.Empty(report.HealedPartitions);
        AssertNoTargetWrites(sink);
        var saved = Assert.Single(await store.GetRecentInspectionReportsAsync(table.Name, 1, default));
        Assert.True(saved.Skipped);

        // A genuinely frozen configuration whose table has no partition column is skipped the same way.
        var frozenUnpartitioned = config with { Tables = [unpartitioned] };
        var again = await engine.RunInspectionAsync(frozenUnpartitioned, unpartitioned, autoHealOverride: false, default);

        Assert.True(again.Succeeded, again.ErrorMessage);
        Assert.True(again.Skipped);
        AssertNoTargetWrites(sink);
        Assert.Empty(await store.GetOpenBatchesAsync(BindingFor(frozenUnpartitioned, unpartitioned).Identity, default));
    }

    // ----- test sink with named temporary partitions and injectable remote faults -----------------

    private sealed class NamedSink : FakeDorisSink, INamedPartitionSink
    {
        private readonly HashSet<string> _temporary = new(StringComparer.Ordinal);
        public PartitionFingerprint? Staged { get; set; }
        public PartitionFingerprint? Formal { get; set; }
        public bool ExistsUnknown { get; set; }
        public bool ThrowBeforeReplace { get; set; }
        public bool LoseReplaceReply { get; set; }
        public bool FailRefresh { get; set; }
        public List<string> Created { get; } = [];
        public List<string> Dropped { get; } = [];
        public List<string> ExistsChecks { get; } = [];

        public void AddTemporary(string name) => _temporary.Add(name);
        public bool HasTemporary(string name) => _temporary.Contains(name);

        public Task CreateNamedPartitionAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly day,
            string name, CancellationToken ct)
        {
            Assert.True(_temporary.Add(name));
            Created.Add(name);
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>(Staged is null ? [] : [Staged]);

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>(Formal is null ? [] : [Formal]);

        public override Task<bool?> TemporaryPartitionExistsAsync(DorisSinkConfig sink, TableSyncConfig table,
            string name, CancellationToken ct)
        {
            ExistsChecks.Add(name);
            if (ExistsUnknown) return Task.FromResult<bool?>(null);
            return Task.FromResult<bool?>(_temporary.Contains(name));
        }

        public override Task ReplacePartitionWithTemporaryAsync(DorisSinkConfig sink, TableSyncConfig table,
            DateOnly partitionDay, string temporaryPartitionName, CancellationToken ct)
        {
            if (ThrowBeforeReplace) return Task.FromException(new IOException("swap_not_sent"));
            if (!_temporary.Remove(temporaryPartitionName))
                return Task.FromException(new IOException("temporary_partition_missing"));
            ReplacedPartitions.Add((partitionDay, temporaryPartitionName));
            Formal = Staged;
            if (LoseReplaceReply) return Task.FromException(new IOException("lost_swap_reply"));
            return Task.CompletedTask;
        }

        public override Task DropTemporaryPartitionIfExistsAsync(DorisSinkConfig sink, TableSyncConfig table,
            string temporaryPartitionName, CancellationToken ct)
        {
            Dropped.Add(temporaryPartitionName);
            _temporary.Remove(temporaryPartitionName);
            return Task.CompletedTask;
        }

        public override Task RefreshMaterializedViewsAsync(DorisSinkConfig sink,
            IReadOnlyList<string> materializedViews, CancellationToken ct) =>
            FailRefresh
                ? Task.FromException(new IOException("refresh_offline"))
                : base.RefreshMaterializedViewsAsync(sink, materializedViews, ct);
    }
}
