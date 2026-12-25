using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2-02: real temporary SQLite proofs for the operation-level recovery ledger gate. The gate must scan every
/// open batch (never short-circuit, never substitute COUNT), must allow read-only inspection while refusing
/// dangerous operations, must distinguish a repair's own verified temporary partition from foreign/unverified
/// ones, and must survive a store reopen without changing labels or schema.
/// </summary>
public sealed class W202RecoveryLedgerGateTests : IDisposable
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const long ExpectedRows = 50_000;
    private const string Temp = "tp_20261221_owned";
    private static readonly DateOnly s_day = new(2026, 12, 21);
    private static readonly DateTimeOffset s_now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w202-");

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

    // ----- fixture -------------------------------------------------------------------------------

    private LetheWakeConfig Config()
    {
        var baseConfig = SyncEngineServiceTests.CreateConfig(Db);
        return baseConfig with
        {
            Tables =
            [
                .. baseConfig.Tables,
                NewTable("other_table", "other-pipe", "ods_other_work"),
                NewTable("clean_table", "clean-pipe", "ods_clean_work")
            ]
        };
    }

    private static TableSyncConfig NewTable(string name, string pipelineId, string targetTable) => new()
    {
        Name = name,
        PipelineId = pipelineId,
        SourceName = "mes_oracle",
        SourceTable = "WORK_" + name.ToUpperInvariant(),
        TargetTable = targetTable,
        Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
        PrimaryKeys = ["ORDER_ID"],
        PartitionColumn = "CREATE_TIME",
        UpdateTimeColumn = "UPDATE_TIME",
        Parallelism = 2,
        BatchRowCount = 2
    };

    /// <summary>0 = primary table, 1 = unrelated pipeline on another target, 2 = clean unrelated pipeline.</summary>
    private ExecutionSnapshot Snapshot() => ExecutionSnapshot.Create(Config());

    private static ExecutionPlanBinding PrimaryBinding(ExecutionSnapshot snapshot) => snapshot.Bind(0);

    private async Task<SqliteStateStore> NewStoreAsync()
    {
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        return store;
    }

    private static TransferBatch Batch(string label, BatchStage stage = BatchStage.Dispatched,
        string? temporaryPartition = null, string? binding = "binding-v1") =>
        new(label, "run-w202", SyncMode.Full, "split-1", 0, Digest, ExpectedRows, temporaryPartition, null, stage)
        {
            Binding = binding,
            LayoutHash = "layout-v1",
            SourceRowEnd = 200_000
        };

    private static RecoveryBatchAnchor Anchor(ExecutionPlanBinding binding, TransferBatch batch) =>
        RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, batch);

    private static BatchRowCounts RowCounts(long loaded = ExpectedRows) => new()
    {
        LoadedRows = loaded,
        FilteredRows = 0,
        TotalRows = loaded,
        UnselectedRows = 0
    };

    private static BatchEvidence EvidenceFor(RecoveryBatchAnchor anchor, string remoteState, BatchRowCounts? rows,
        string transactionId = "txn-1", int attempt = 1) => new()
    {
        ProjectName = anchor.Identity.ProjectName,
        PipelineId = anchor.Identity.PipelineId,
        MappingHash = anchor.Identity.MappingHash,
        TargetKey = anchor.Identity.TargetKey,
        TargetInstance = anchor.Target.TargetInstance,
        TargetDatabase = anchor.Target.TargetDatabase,
        TargetTable = anchor.Target.TargetTable,
        Label = anchor.Label,
        Digest = anchor.Digest,
        Range = anchor.Range,
        Attempt = attempt,
        Stage = BatchEvidenceStage.Observed,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_now,
        RemoteState = remoteState,
        TransactionId = transactionId,
        Rows = rows
    };

    private static async Task CommitEvidenceAsync(SqliteStateStore store, ExecutionPlanBinding binding,
        TransferBatch batch, string remoteState, BatchRowCounts? rows, string observationId,
        BatchStage stage = BatchStage.Dispatched)
    {
        var anchor = Anchor(binding, batch);
        var commit = new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = batch with { Stage = stage },
            Evidence = EvidenceFor(anchor, remoteState, rows),
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = 0,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(anchor.Label, 1, observationId)
        };
        var result = await store.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);
    }

    private static PendingOperation PendingRepair(string id, string temporary, string? binding = "binding-v1",
        DateOnly? day = null, OperationKind kind = OperationKind.Repair, OperationState state = OperationState.Replacing) =>
        new(id, kind, temporary, state, Day: day ?? s_day) { Binding = binding };

    private static RecoveryOperationGateRequest Request(ExecutionPlanBinding binding, RecoveryOperationKind operation,
        string? activeTemporaryPartition = null, string? activeOperationId = null, DateOnly? targetDay = null) => new()
    {
        Identity = binding.Identity,
        TrustedBinding = binding,
        Operation = operation,
        ActiveTemporaryPartition = activeTemporaryPartition,
        ActiveOperationId = activeOperationId,
        TargetPartitionDay = targetDay,
        NowUtc = s_now
    };

    // ---------------------------------------------------------------------------------------------
    // 1. Full scan (UNKNOWN + VISIBLE missing in the SAME round) and read-only exemption
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task FullScan_UnknownAndVisibleMissing_AreBothAdjudicated_ReadOnlyAlwaysAllowed_UnrelatedPipelinesNotStarved()
    {
        var snapshot = Snapshot();
        var binding = PrimaryBinding(snapshot);
        var store = await NewStoreAsync();
        const string unknownLabel = "lw_w202_a_unknown";
        const string visibleLabel = "lw_w202_b_visible_missing";
        const string otherLabel = "lw_w202_other_pipeline_unknown";

        // Batch A: durably Dispatched, no evidence at all -> DispatchedUnverified (UNKNOWN).
        await store.RecordBatchAsync(binding.Identity, Batch(unknownLabel, BatchStage.Dispatched), default);

        // Batch B: VISIBLE but its counts are absent -> VisibleCountsMissing (VISIBLE missing evidence).
        await CommitEvidenceAsync(store, binding, Batch(visibleLabel, BatchStage.Dispatched),
            remoteState: "VISIBLE", rows: null, observationId: "visible-missing");

        // Unrelated pipeline on a different target has its own unresolved batch. It must not enter this gate.
        var unrelated = snapshot.Bind(1);
        await store.RecordBatchAsync(unrelated.Identity,
            Batch(otherLabel, BatchStage.Dispatched, binding: "binding-v1"), default);

        var inspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly), default);
        Assert.True(inspect.Allowed);
        Assert.True(inspect.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.VisibleRowMismatch, inspect.BlockerCode);
        Assert.Equal(2, inspect.ScannedBatchCount);
        Assert.Equal(2, inspect.UnresolvedBatchCount);
        Assert.Equal(1, inspect.VisibleMismatchCount);
        Assert.Equal([unknownLabel, visibleLabel], inspect.BlockingLabels);
        Assert.Empty(inspect.OwnedLabels);
        Assert.Equal(2, inspect.Snapshots.Count);
        Assert.Equal(2, inspect.Ledger!.Batches.Count);

        // No short-circuit: both batches were probed and keep their own exact outcome.
        var unknownSnapshot = inspect.Snapshots.Single(s => s.Anchor.Label == unknownLabel);
        Assert.Equal(0, unknownSnapshot.EvidenceVersion);
        Assert.Empty(unknownSnapshot.Evidence);
        Assert.Null(unknownSnapshot.State);
        var visibleSnapshot = inspect.Snapshots.Single(s => s.Anchor.Label == visibleLabel);
        Assert.Equal(1, visibleSnapshot.EvidenceVersion);
        Assert.Single(visibleSnapshot.Evidence);
        Assert.NotNull(visibleSnapshot.State);
        Assert.Equal(RecoveryBatchOutcome.DispatchedUnverified,
            inspect.Ledger!.Batches.Single(b => b.Anchor.Label == unknownLabel).Outcome);
        var visibleReview = inspect.Ledger!.Batches.Single(b => b.Anchor.Label == visibleLabel);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, visibleReview.Outcome);
        Assert.Equal("visible_rows_unverified", visibleReview.Decision.ReasonCode);

        // The unrelated pipeline's batch was never scanned or counted against this target.
        Assert.DoesNotContain(otherLabel, inspect.BlockingLabels);
        Assert.DoesNotContain(inspect.Snapshots, s => s.Anchor.Label == otherLabel);

        // RecoveryVerify is equally read-only and equally complete.
        var verify = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.RecoveryVerify), default);
        Assert.True(verify.Allowed);
        Assert.True(verify.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.VisibleRowMismatch, verify.BlockerCode);
        Assert.Equal(2, verify.ScannedBatchCount);
        Assert.Equal(2, verify.UnresolvedBatchCount);
        Assert.Equal(1, verify.VisibleMismatchCount);
        Assert.Equal(2, verify.Snapshots.Count);

        // Every dangerous operation is blocked for the same reason and reports the same complete batches.
        foreach (var dangerous in new[]
                 {
                     RecoveryOperationKind.SyncWrite, RecoveryOperationKind.PartitionRebuild,
                     RecoveryOperationKind.PartitionRecover
                 })
        {
            var decision = await RecoveryOperationGate.EvaluateAsync(store, Request(binding, dangerous), default);
            Assert.False(decision.Allowed);
            Assert.Equal(RecoveryOperationGateCodes.VisibleRowMismatch, decision.BlockerCode);
            Assert.Equal(2, decision.ScannedBatchCount);
            Assert.Equal(2, decision.UnresolvedBatchCount);
            Assert.Equal(1, decision.VisibleMismatchCount);
            Assert.Equal([unknownLabel, visibleLabel], decision.BlockingLabels);
            Assert.Equal(2, decision.Snapshots.Count);
            Assert.NotNull(decision.Ledger);
            Assert.False(decision.Ledger!.Clear);
            Assert.True(decision.ReadOnlyInspectionAllowed);
        }

        // The unrelated pipeline still gets its own independent decision (it sees its own one batch, not ours).
        var unrelatedDecision = await RecoveryOperationGate.EvaluateAsync(store,
            Request(unrelated, RecoveryOperationKind.SyncWrite), default);
        Assert.False(unrelatedDecision.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, unrelatedDecision.BlockerCode);
        Assert.Equal(1, unrelatedDecision.ScannedBatchCount);
        Assert.Equal([otherLabel], unrelatedDecision.BlockingLabels);
        Assert.True((await RecoveryOperationGate.EvaluateAsync(store,
            Request(unrelated, RecoveryOperationKind.InspectReadOnly), default)).Allowed);

        // A clean pipeline on yet another target is NOT starved by the primary target's unresolved work.
        var clean = snapshot.Bind(2);
        var cleanSync = await RecoveryOperationGate.EvaluateAsync(store,
            Request(clean, RecoveryOperationKind.SyncWrite), default);
        Assert.True(cleanSync.Allowed);
        Assert.Null(cleanSync.BlockerCode);
        Assert.Equal(0, cleanSync.ScannedBatchCount);
        Assert.Empty(cleanSync.BlockingLabels);
        Assert.Equal(0, cleanSync.UnresolvedBatchCount);
        Assert.NotNull(cleanSync.Ledger);
        Assert.True(cleanSync.Ledger!.Clear);

        var cleanRebuild = await RecoveryOperationGate.EvaluateAsync(store,
            Request(clean, RecoveryOperationKind.PartitionRebuild), default);
        Assert.True(cleanRebuild.Allowed);
        Assert.Null(cleanRebuild.BlockerCode);
    }

    // ---------------------------------------------------------------------------------------------
    // 2. The repair's own verified temporary partition is exempt (never self-locks); others are not
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task OwnedVerifiedTemporaryPartition_AllowsRebuildAndRecover_AndSurvivesRestartWithStableLabels()
    {
        var binding = PrimaryBinding(Snapshot());
        var store = await NewStoreAsync();
        const string label = "lw_w202_owned_verified";
        await store.SaveOperationAsync(binding.Identity, PendingRepair("op-owned", Temp), default);
        await CommitEvidenceAsync(store, binding, Batch(label, BatchStage.Verified, Temp),
            remoteState: "VISIBLE", rows: RowCounts(), observationId: "owned-verified", stage: BatchStage.Verified);

        var schemaBefore = W1AEvidenceTestKit.Snapshot(Db);

        var rebuild = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, Temp, "op-owned", s_day), default);
        Assert.True(rebuild.Allowed);
        Assert.Null(rebuild.BlockerCode);
        Assert.Equal(1, rebuild.ScannedBatchCount);
        Assert.Equal(0, rebuild.UnresolvedBatchCount);
        Assert.Equal(0, rebuild.VisibleMismatchCount);
        Assert.Empty(rebuild.BlockingLabels);
        Assert.Equal([label], rebuild.OwnedLabels);
        Assert.Equal(1, rebuild.Snapshots.Count);
        Assert.True(rebuild.Ledger!.Clear);
        Assert.Equal(RecoveryBatchOutcome.Verified, rebuild.Ledger!.Batches.Single().Outcome);

        var recover = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRecover, Temp, "op-owned", s_day), default);
        Assert.True(recover.Allowed);
        Assert.Null(recover.BlockerCode);
        Assert.Equal([label], recover.OwnedLabels);

        var inspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly, Temp, "op-owned", s_day), default);
        Assert.True(inspect.Allowed);
        Assert.True(inspect.ReadOnlyInspectionAllowed);
        Assert.Null(inspect.BlockerCode);
        Assert.Equal([label], inspect.OwnedLabels);
        Assert.Empty(inspect.BlockingLabels);

        // The optional expected-binding overload additionally checks the plan binding hash on the batch and
        // the pending operation. Matching is allowed, a different hash is a binding mismatch and never owned.
        var matched = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, Temp, "op-owned", s_day), "binding-v1", default);
        Assert.True(matched.Allowed);
        var stale = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, Temp, "op-owned", s_day), "binding-stale", default);
        Assert.False(stale.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.BindingMismatch, stale.BlockerCode);
        Assert.Empty(stale.OwnedLabels);
        Assert.Equal([label], stale.BlockingLabels);

        // A claim that does not match the persisted pending operation cannot confer ownership.
        var wrongId = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, Temp, "op-not-the-owner", s_day), default);
        Assert.False(wrongId.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, wrongId.BlockerCode);
        Assert.Empty(wrongId.OwnedLabels);
        Assert.Contains(label, wrongId.BlockingLabels);

        // A wrong target day for the same operation also invalidates ownership.
        var wrongDay = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, Temp, "op-owned", s_day.AddDays(-1)), default);
        Assert.False(wrongDay.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, wrongDay.BlockerCode);
        Assert.Empty(wrongDay.OwnedLabels);

        // Read-only inspection is still allowed with the same truthful blocker.
        var wrongIdInspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly, Temp, "op-not-the-owner", s_day), default);
        Assert.True(wrongIdInspect.Allowed);
        Assert.True(wrongIdInspect.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, wrongIdInspect.BlockerCode);
        Assert.Equal(1, wrongIdInspect.ScannedBatchCount);
        Assert.Equal(RecoveryBatchOutcome.Verified, wrongIdInspect.Ledger!.Batches.Single().Outcome);

        // Reopen the same SQLite database: labels, outcome, ownership and the zero-schema-change proof are stable.
        TestDatabase.Release(Db);
        var reopened = new SqliteStateStore(Db);
        var reopenedBinding = PrimaryBinding(Snapshot());
        var persisted = await reopened.GetOpenBatchesAsync(reopenedBinding.Identity, default);
        Assert.Equal([label], persisted.Select(b => b.Label));
        Assert.Equal(Temp, persisted.Single().TemporaryPartition);
        var persistedPending = await reopened.GetPendingAsync(reopenedBinding.Identity, default);
        Assert.Equal(["op-owned"], persistedPending.Select(op => op.Id));

        var afterRestart = await RecoveryOperationGate.EvaluateAsync(reopened,
            Request(reopenedBinding, RecoveryOperationKind.PartitionRebuild, Temp, "op-owned", s_day), default);
        Assert.True(afterRestart.Allowed);
        Assert.Null(afterRestart.BlockerCode);
        Assert.Equal([label], afterRestart.OwnedLabels);
        Assert.Empty(afterRestart.BlockingLabels);
        Assert.Equal(1, afterRestart.ScannedBatchCount);
        Assert.Equal(RecoveryBatchOutcome.Verified, afterRestart.Ledger!.Batches.Single().Outcome);
        Assert.True(afterRestart.Ledger!.Clear);

        // The gate is read-only: the full database (schema + every row) is byte-for-byte identical before/after.
        Assert.Equal(schemaBefore, W1AEvidenceTestKit.Snapshot(Db));
    }

    [Fact]
    public async Task UnverifiedTemporaryPartition_StillBlocksEvenWhenClaimedByActiveRepair()
    {
        var binding = PrimaryBinding(Snapshot());
        var store = await NewStoreAsync();
        const string label = "lw_w202_owned_unknown";
        const string temp = "tp_20261221_unverified";
        await store.SaveOperationAsync(binding.Identity,
            PendingRepair("op-unverified", temp), default);
        await store.RecordBatchAsync(binding.Identity, Batch(label, BatchStage.Dispatched, temp), default);

        foreach (var dangerous in new[]
                 {
                     RecoveryOperationKind.PartitionRebuild, RecoveryOperationKind.PartitionRecover,
                     RecoveryOperationKind.SyncWrite
                 })
        {
            var decision = await RecoveryOperationGate.EvaluateAsync(store,
                Request(binding, dangerous, temp, "op-unverified", s_day), default);
            Assert.False(decision.Allowed);
            Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, decision.BlockerCode);
            Assert.Equal(1, decision.ScannedBatchCount);
            Assert.Equal(1, decision.UnresolvedBatchCount);
            Assert.Equal(0, decision.VisibleMismatchCount);
            Assert.Empty(decision.OwnedLabels);
            Assert.Equal([label], decision.BlockingLabels);
            Assert.Equal(RecoveryBatchOutcome.DispatchedUnverified,
                decision.Ledger!.Batches.Single().Outcome);
            Assert.False(decision.Ledger!.Clear);
        }

        // A verified-evidence temp batch with a stale binding is also never owned and is blocked as a mismatch.
        const string staleLabel = "lw_w202_owned_stale_binding";
        const string staleTemp = "tp_20261221_stale";
        await store.SaveOperationAsync(binding.Identity,
            PendingRepair("op-stale", staleTemp), default);
        await CommitEvidenceAsync(store, binding, Batch(staleLabel, BatchStage.Verified, staleTemp, "binding-stale"),
            remoteState: "VISIBLE", rows: RowCounts(), observationId: "stale-binding", stage: BatchStage.Verified);

        var stale = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, staleTemp, "op-stale", s_day), default);
        Assert.False(stale.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.BindingMismatch, stale.BlockerCode);
        Assert.Empty(stale.OwnedLabels);
        Assert.Contains(staleLabel, stale.BlockingLabels);
        Assert.Equal(2, stale.ScannedBatchCount);
        // The earlier Dispatched temp batch is still open in this store; the stale-binding batch itself is
        // evidence-Verified and blocks separately through the BindingMismatch code (never owned).
        Assert.Equal(1, stale.UnresolvedBatchCount);
        Assert.Equal(RecoveryBatchOutcome.DispatchedUnverified,
            stale.Ledger!.Batches.Single(b => b.Anchor.Label == label).Outcome);
        Assert.Equal(RecoveryBatchOutcome.Verified,
            stale.Ledger!.Batches.Single(b => b.Anchor.Label == staleLabel).Outcome);
    }

    // ---------------------------------------------------------------------------------------------
    // 3. A foreign temporary partition / another open repair operation is never disturbed
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task OtherTemporaryPartition_AndOtherPendingRepair_BlockDangerousActions_WhileOwnedStaysExempt()
    {
        var binding = PrimaryBinding(Snapshot());
        var store = await NewStoreAsync();
        const string ownedLabel = "lw_w202_owned_for_foreign_test";
        const string foreignLabel = "lw_w202_foreign_temp";
        const string foreignTemp = "tp_20261221_foreign";
        await store.SaveOperationAsync(binding.Identity, PendingRepair("op-ours", Temp), default);
        await store.SaveOperationAsync(binding.Identity,
            PendingRepair("op-foreign", foreignTemp, day: s_day.AddDays(1), kind: OperationKind.Cleanup,
                state: OperationState.Waiting), default);
        await CommitEvidenceAsync(store, binding, Batch(ownedLabel, BatchStage.Verified, Temp),
            remoteState: "VISIBLE", rows: RowCounts(), observationId: "owned-for-foreign", stage: BatchStage.Verified);
        await CommitEvidenceAsync(store, binding, Batch(foreignLabel, BatchStage.Verified, foreignTemp),
            remoteState: "VISIBLE", rows: RowCounts(), observationId: "foreign-verified", stage: BatchStage.Verified);

        var rebuild = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild, Temp, "op-ours", s_day), default);
        Assert.False(rebuild.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, rebuild.BlockerCode);
        Assert.Equal([ownedLabel], rebuild.OwnedLabels);
        Assert.Equal([foreignLabel], rebuild.BlockingLabels);
        Assert.Equal(2, rebuild.ScannedBatchCount);
        Assert.Equal(0, rebuild.UnresolvedBatchCount);
        Assert.Equal(0, rebuild.VisibleMismatchCount);
        Assert.True(rebuild.Ledger!.Clear); // evidence is clear, but ownership/pending work still refuses the swap
        Assert.Equal(2, rebuild.Ledger!.Batches.Count);

        var recover = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRecover, Temp, "op-ours", s_day), default);
        Assert.False(recover.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, recover.BlockerCode);
        Assert.Equal([ownedLabel], recover.OwnedLabels);

        // Read-only inspection still completes all batches and reports the conflict without throwing.
        var inspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly, Temp, "op-ours", s_day), default);
        Assert.True(inspect.Allowed);
        Assert.True(inspect.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, inspect.BlockerCode);
        Assert.Equal(2, inspect.ScannedBatchCount);
        Assert.Equal(2, inspect.Snapshots.Count);
        Assert.Equal([ownedLabel], inspect.OwnedLabels);
        Assert.Equal([foreignLabel], inspect.BlockingLabels);
        Assert.Equal(0, inspect.UnresolvedBatchCount);
        Assert.Equal(0, inspect.VisibleMismatchCount);
    }

    [Fact]
    public async Task PendingRepairWithoutAnyBatch_StillBlocksAnotherRepair()
    {
        var binding = PrimaryBinding(Snapshot());
        var store = await NewStoreAsync();
        await store.SaveOperationAsync(binding.Identity,
            PendingRepair("op-other-only", "tp_20261221_other_only", day: s_day.AddDays(2)), default);

        var rebuild = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.PartitionRebuild), default);
        Assert.False(rebuild.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, rebuild.BlockerCode);
        Assert.Equal(0, rebuild.ScannedBatchCount);
        Assert.Empty(rebuild.Snapshots);
        Assert.NotNull(rebuild.Ledger);
        Assert.True(rebuild.Ledger!.Clear); // no evidence work; the open repair op itself is the conflict
    }

    // ---------------------------------------------------------------------------------------------
    // 4. Formal-table open batches block rebuild/recover; a non-repair pending refresh must not
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task VerifiedMainTableBatch_BlocksRebuildWithResumeSync_ButAllowsSyncWrite_AndIgnoresNonRepairPending()
    {
        var binding = PrimaryBinding(Snapshot());
        var store = await NewStoreAsync();
        const string label = "lw_w202_main_verified";
        await CommitEvidenceAsync(store, binding, Batch(label, BatchStage.Verified),
            remoteState: "VISIBLE", rows: RowCounts(), observationId: "main-verified", stage: BatchStage.Verified);
        // Non-repair downstream work (refresh) must not be mistaken for a competing partition operation.
        await store.SaveOperationAsync(binding.Identity,
            new PendingOperation("op-refresh", OperationKind.Refresh, "dws_mes_order_wide",
                OperationState.Submitted) { Binding = "binding-v1" }, default);

        foreach (var dangerous in new[] { RecoveryOperationKind.PartitionRebuild, RecoveryOperationKind.PartitionRecover })
        {
            var decision = await RecoveryOperationGate.EvaluateAsync(store, Request(binding, dangerous), default);
            Assert.False(decision.Allowed);
            Assert.Equal(RecoveryOperationGateCodes.ResumeSyncBeforeRepair, decision.BlockerCode);
            Assert.Equal(1, decision.ScannedBatchCount);
            Assert.Equal(0, decision.UnresolvedBatchCount);
            Assert.Equal(0, decision.VisibleMismatchCount);
            Assert.Equal([label], decision.BlockingLabels);
            Assert.Empty(decision.OwnedLabels);
            Assert.Equal(1, decision.Ledger!.Batches.Count);
            Assert.True(decision.Ledger!.Clear);
        }

        var sync = await RecoveryOperationGate.EvaluateAsync(store, Request(binding, RecoveryOperationKind.SyncWrite), default);
        Assert.True(sync.Allowed);
        Assert.Null(sync.BlockerCode);
        Assert.Equal(1, sync.ScannedBatchCount);
        Assert.Empty(sync.BlockingLabels);
        Assert.Equal(1, sync.Ledger!.Batches.Count);
        Assert.Equal(RecoveryBatchOutcome.Verified, sync.Ledger!.Batches.Single().Outcome);

        var inspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly), default);
        Assert.True(inspect.Allowed);
        Assert.True(inspect.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.ResumeSyncBeforeRepair, inspect.BlockerCode);
        Assert.Equal(1, inspect.ScannedBatchCount);
        Assert.Equal(1, inspect.Snapshots.Count);
    }

    // ---------------------------------------------------------------------------------------------
    // 5. Same-target work under another mapping / other target isolation
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task DifferentMappingSameTarget_OpenWorkBlocksEveryDangerousAction_ButDoesNotStarveOtherTargets()
    {
        var snapshot = Snapshot();
        var binding = PrimaryBinding(snapshot);
        var store = await NewStoreAsync();
        const string foreignLabel = "lw_w202_other_mapping_open";
        var otherMapping = binding.Identity with { MappingHash = "mapping-other-w202" };
        await store.RecordBatchAsync(otherMapping, Batch(foreignLabel, BatchStage.Dispatched), default);

        foreach (var dangerous in new[]
                 {
                     RecoveryOperationKind.SyncWrite, RecoveryOperationKind.PartitionRebuild,
                     RecoveryOperationKind.PartitionRecover
                 })
        {
            var decision = await RecoveryOperationGate.EvaluateAsync(store, Request(binding, dangerous), default);
            Assert.False(decision.Allowed);
            Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, decision.BlockerCode);
            Assert.Equal(0, decision.ScannedBatchCount);
            Assert.Equal([foreignLabel], decision.BlockingLabels);
            Assert.Empty(decision.Snapshots);
            Assert.NotNull(decision.Ledger);
            Assert.True(decision.Ledger!.Clear);
        }

        var inspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly), default);
        Assert.True(inspect.Allowed);
        Assert.True(inspect.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, inspect.BlockerCode);
        Assert.Equal(0, inspect.ScannedBatchCount);
        Assert.Equal([foreignLabel], inspect.BlockingLabels);

        // Another target (even with its own clean target) is unaffected and independently allowed.
        var otherTarget = snapshot.Bind(1);
        var otherSync = await RecoveryOperationGate.EvaluateAsync(store,
            Request(otherTarget, RecoveryOperationKind.SyncWrite), default);
        Assert.True(otherSync.Allowed);
        Assert.Null(otherSync.BlockerCode);
        Assert.Empty(otherSync.BlockingLabels);

        var clean = snapshot.Bind(2);
        Assert.True((await RecoveryOperationGate.EvaluateAsync(store,
            Request(clean, RecoveryOperationKind.PartitionRebuild), default)).Allowed);
    }

    [Fact]
    public async Task TargetHistoryFromAnotherMapping_BlocksPartitionRepairsOnly()
    {
        var binding = PrimaryBinding(Snapshot());
        var store = await NewStoreAsync();
        var historyIdentity = binding.Identity with { MappingHash = "mapping-history-w202" };
        await store.InitializeCheckpointAsync(historyIdentity,
            new SyncWatermark(s_now, null, s_now), importLegacy: false, default);
        Assert.True(await store.HasOtherMappingAsync(binding.Identity, default));

        foreach (var dangerous in new[] { RecoveryOperationKind.PartitionRebuild, RecoveryOperationKind.PartitionRecover })
        {
            var decision = await RecoveryOperationGate.EvaluateAsync(store, Request(binding, dangerous), default);
            Assert.False(decision.Allowed);
            Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, decision.BlockerCode);
            Assert.Equal(0, decision.ScannedBatchCount);
            Assert.Empty(decision.BlockingLabels);
        }

        // A committed history row is not an open batch: a normal sync write is not blocked by it.
        var sync = await RecoveryOperationGate.EvaluateAsync(store, Request(binding, RecoveryOperationKind.SyncWrite), default);
        Assert.True(sync.Allowed);
        Assert.Null(sync.BlockerCode);
        Assert.Equal(0, sync.ScannedBatchCount);

        var inspect = await RecoveryOperationGate.EvaluateAsync(store,
            Request(binding, RecoveryOperationKind.InspectReadOnly), default);
        Assert.True(inspect.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, inspect.BlockerCode);
        Assert.Equal(0, inspect.ScannedBatchCount);
    }

    // ---------------------------------------------------------------------------------------------
    // 6. Trusted binding mismatches / missing binding: dangerous refused, read-only still allowed
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task BindingMismatch_AndMissingTrustedBinding_BlockDangerous_ButReadOnlyStillAllowed()
    {
        var snapshot = Snapshot();
        var binding = PrimaryBinding(snapshot);
        var store = await NewStoreAsync();
        const string label = "lw_w202_binding_main";
        await CommitEvidenceAsync(store, binding, Batch(label, BatchStage.Verified),
            remoteState: "VISIBLE", rows: RowCounts(), observationId: "binding-main", stage: BatchStage.Verified);

        var mismatched = Request(binding, RecoveryOperationKind.PartitionRebuild) with
        {
            TrustedBinding = snapshot.Bind(1)
        };
        var dangerous = await RecoveryOperationGate.EvaluateAsync(store, mismatched, default);
        Assert.False(dangerous.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.BindingMismatch, dangerous.BlockerCode);

        var readOnly = await RecoveryOperationGate.EvaluateAsync(store,
            mismatched with { Operation = RecoveryOperationKind.InspectReadOnly }, default);
        Assert.True(readOnly.Allowed);
        Assert.True(readOnly.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.BindingMismatch, readOnly.BlockerCode);

        // A missing trusted binding/target is never a reason to throw or block read-only inspection.
        var missing = Request(binding, RecoveryOperationKind.PartitionRebuild) with { TrustedBinding = null! };
        var missingDangerous = await RecoveryOperationGate.EvaluateAsync(store, missing, default);
        Assert.False(missingDangerous.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.TrustedBindingMissing, missingDangerous.BlockerCode);
        Assert.Equal(0, missingDangerous.ScannedBatchCount);
        Assert.Null(missingDangerous.Ledger);

        var missingReadOnly = await RecoveryOperationGate.EvaluateAsync(store,
            missing with { Operation = RecoveryOperationKind.RecoveryVerify }, default);
        Assert.True(missingReadOnly.Allowed);
        Assert.True(missingReadOnly.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.TrustedBindingMissing, missingReadOnly.BlockerCode);
        Assert.Empty(missingReadOnly.Snapshots);
        Assert.Empty(missingReadOnly.BlockingLabels);
    }

    // ---------------------------------------------------------------------------------------------
    // 7. Legacy store without IBatchEvidenceCommitter: conservative Stage/TemporaryPartition/Binding
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task LegacyStore_WithoutEvidenceCommitter_UsesConservativeStageOwnershipAndBindingRules()
    {
        var binding = PrimaryBinding(Snapshot());
        const string label = "lw_w202_legacy_batch";
        const string temp = "tp_20261221_legacy_owned";

        // 7a. Formal-table Stage=Dispatched (not Verified) blocks every dangerous action; read-only stays legal.
        var dispatched = new LegacyStore { Open = [Batch(label, BatchStage.Dispatched)], Pending = [] };
        foreach (var op in new[]
                 {
                     RecoveryOperationKind.SyncWrite, RecoveryOperationKind.PartitionRebuild,
                     RecoveryOperationKind.PartitionRecover
                 })
        {
            var decision = await RecoveryOperationGate.EvaluateAsync(dispatched, Request(binding, op), default);
            Assert.False(decision.Allowed);
            Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, decision.BlockerCode);
            Assert.Equal(1, decision.ScannedBatchCount);
            Assert.Equal(1, decision.UnresolvedBatchCount);
            Assert.Equal(0, decision.VisibleMismatchCount);
            Assert.Equal([label], decision.BlockingLabels);
            Assert.Empty(decision.Snapshots);
            Assert.Null(decision.Ledger);
            Assert.True(decision.ReadOnlyInspectionAllowed);
        }

        var legacyInspect = await RecoveryOperationGate.EvaluateAsync(dispatched,
            Request(binding, RecoveryOperationKind.InspectReadOnly), default);
        Assert.True(legacyInspect.Allowed);
        Assert.True(legacyInspect.ReadOnlyInspectionAllowed);
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, legacyInspect.BlockerCode);
        Assert.Null(legacyInspect.Ledger);
        Assert.Empty(legacyInspect.Snapshots);

        // 7b. Formal-table Stage=Verified: rebuild/recover block with resume_sync_before_repair, sync write is safe.
        var verifiedMain = new LegacyStore { Open = [Batch(label, BatchStage.Verified)], Pending = [] };
        var mainRebuild = await RecoveryOperationGate.EvaluateAsync(verifiedMain,
            Request(binding, RecoveryOperationKind.PartitionRebuild), default);
        Assert.False(mainRebuild.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.ResumeSyncBeforeRepair, mainRebuild.BlockerCode);
        Assert.Equal(0, mainRebuild.UnresolvedBatchCount);
        Assert.Null(mainRebuild.Ledger);
        var mainSync = await RecoveryOperationGate.EvaluateAsync(verifiedMain,
            Request(binding, RecoveryOperationKind.SyncWrite), default);
        Assert.True(mainSync.Allowed);
        Assert.Null(mainSync.BlockerCode);

        // 7c. Verified temporary partition is blocked unless it is the claimed active repair's own.
        var tempNoOwner = new LegacyStore { Open = [Batch(label, BatchStage.Verified, temp)], Pending = [] };
        var noOwner = await RecoveryOperationGate.EvaluateAsync(tempNoOwner,
            Request(binding, RecoveryOperationKind.PartitionRebuild, temp, "op-legacy", s_day), default);
        Assert.False(noOwner.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, noOwner.BlockerCode);
        Assert.Empty(noOwner.OwnedLabels);
        Assert.Equal([label], noOwner.BlockingLabels);

        var owned = new LegacyStore
        {
            Open = [Batch(label, BatchStage.Verified, temp)],
            Pending = [PendingRepair("op-legacy", temp)]
        };
        var ownedRebuild = await RecoveryOperationGate.EvaluateAsync(owned,
            Request(binding, RecoveryOperationKind.PartitionRebuild, temp, "op-legacy", s_day), default);
        Assert.True(ownedRebuild.Allowed);
        Assert.Null(ownedRebuild.BlockerCode);
        Assert.Equal([label], ownedRebuild.OwnedLabels);
        Assert.Empty(ownedRebuild.BlockingLabels);

        // 7d. Owned but not Verified (no committer: Stage decides) is still blocked.
        var unverifiedOwned = new LegacyStore
        {
            Open = [Batch(label, BatchStage.Dispatched, temp)],
            Pending = [PendingRepair("op-legacy", temp)]
        };
        var unverified = await RecoveryOperationGate.EvaluateAsync(unverifiedOwned,
            Request(binding, RecoveryOperationKind.PartitionRebuild, temp, "op-legacy", s_day), default);
        Assert.False(unverified.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, unverified.BlockerCode);
        Assert.Empty(unverified.OwnedLabels);

        // 7e. A binding conflict against the owning pending operation is never overlooked in the fallback.
        var staleOwned = new LegacyStore
        {
            Open = [Batch(label, BatchStage.Verified, temp, binding: "binding-stale")],
            Pending = [PendingRepair("op-legacy", temp)]
        };
        var stale = await RecoveryOperationGate.EvaluateAsync(staleOwned,
            Request(binding, RecoveryOperationKind.PartitionRebuild, temp, "op-legacy", s_day), default);
        Assert.False(stale.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.BindingMismatch, stale.BlockerCode);
        Assert.Empty(stale.OwnedLabels);
        Assert.Equal([label], stale.BlockingLabels);

        // 7f. Legacy fallback without an inventory: HasIncompatibleWorkAsync conservatively blocks danger.
        var incompatible = new LegacyStore { Open = [], Pending = [], Incompatible = true };
        var incompat = await RecoveryOperationGate.EvaluateAsync(incompatible,
            Request(binding, RecoveryOperationKind.PartitionRebuild), default);
        Assert.False(incompat.Allowed);
        Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, incompat.BlockerCode);
    }

    /// <summary>A minimal legacy journal: no IBatchEvidenceCommitter, no IRecoveryInventory, no ITargetHistory.</summary>
    private sealed class LegacyStore : IRecoveryStore
    {
        public IReadOnlyList<TransferBatch> Open { get; init; } = [];
        public IReadOnlyList<PendingOperation> Pending { get; init; } = [];
        public bool Incompatible { get; init; }

        public Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CheckpointReference>>([]);

        public Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct) =>
            Task.FromResult<SyncWatermark?>(null);

        public Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult<SyncWatermark?>(null);

        public Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy,
            CancellationToken ct) => Task.CompletedTask;

        public Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult(Incompatible);

        public Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult(Open);

        public Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct) =>
            throw new NotSupportedException("legacy_store_read_only");

        public Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult(Pending);

        public Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
            throw new NotSupportedException("legacy_store_read_only");

        public Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct) =>
            throw new NotSupportedException("legacy_store_read_only");

        public Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult<DateOnly?>(null);

        public Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct) =>
            throw new NotSupportedException("legacy_store_read_only");
    }
}
