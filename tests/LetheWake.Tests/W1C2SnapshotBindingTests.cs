using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1-01 from the 05-C2 side: after a config reload the old run's work is never visible through the
/// new MappingHash, so it must be found through the trusted-binding audit and rejected explicitly.
/// </summary>
public sealed class W1C2SnapshotBindingTests
{
    private static BatchEvidenceTarget PluginTarget(string targetKey, string scope) => new()
    {
        TargetKey = targetKey,
        TargetInstance = "plugin-instance",
        TargetDatabase = "",
        TargetTable = "audit_ledger",
        TargetScopeKind = BatchEvidenceTargetScopeKind.PluginNative,
        TargetScope = scope
    };

    [Fact]
    public async Task ReloadedPlan_SameTargetKeyNewMapping_DoesNotTreatOldWorkAsCleanFirstWrite()
    {
        var oldIdentity = W1C2Fixtures.Identity(mappingHash: "mapping-old", targetKey: "target-key-shared");
        var newIdentity = W1C2Fixtures.Identity(mappingHash: "mapping-new", targetKey: "target-key-shared");
        var oldTarget = PluginTarget("target-key-shared", "plugin:lethewake.v2:old-scope");
        var newTarget = PluginTarget("target-key-shared", "plugin:lethewake.v2:new-scope");
        var oldPlan = W1C2Fixtures.Plan(oldIdentity, oldTarget, "binding-old");
        var newPlan = W1C2Fixtures.Plan(newIdentity, newTarget, "binding-new");

        var oldAnchor = W1C2Fixtures.Anchor("lw_old_batch", identity: oldIdentity, target: oldTarget,
            binding: "binding-old");
        var oldBatch = W1C2Fixtures.Batch(oldAnchor, BatchStage.Dispatched);

        // The reloaded plan cannot be used to register, query or retry the old anchor.
        Assert.Equal("recovery_binding_mismatch", RecoveryPlanBindingRules.Validate(newPlan, oldAnchor));
        Assert.Null(RecoveryPlanBindingRules.Validate(oldPlan, oldAnchor));
        Assert.NotEqual(oldAnchor.Stream, (oldAnchor with { Identity = newIdentity }).Stream); // mapping in stream
        Assert.Equal(oldAnchor.Stream.TargetKey, (oldAnchor with { Identity = newIdentity }).Stream.TargetKey);

        // The new MappingHash query is empty, but the project inventory still shows the old batch.
        var oldWork = new OpenWork(oldIdentity.ProjectName, oldIdentity.PipelineId, oldIdentity.MappingHash,
            oldIdentity.TargetKey, oldAnchor.Label, "Batch", "Dispatched", oldAnchor.Binding);
        var audit = RecoveryBindingAuditor.Audit(newPlan, [], [oldWork]);

        Assert.False(audit.Compatible);
        Assert.Equal("mapping_has_unfinished_work", audit.ReasonCode);
        Assert.False(audit.CleanFirstWrite);
        Assert.Empty(audit.OpenBatches);
        var found = Assert.Single(audit.OldWork);
        Assert.Equal(oldAnchor.Label, found.Label);
        Assert.Equal("mapping-old", found.MappingHash);
        Assert.Equal("binding-old", found.Binding);
        Assert.Equal("Dispatched", found.Stage);

        // The old plan itself still sees its own open batch, so it is not a clean first write either.
        var oldAudit = RecoveryBindingAuditor.Audit(oldPlan, [oldBatch], [oldWork]);
        Assert.True(oldAudit.Compatible);
        Assert.False(oldAudit.CleanFirstWrite);
        Assert.Single(oldAudit.OpenBatches);

        // Only once the old work is gone is the new plan a clean first write.
        var clean = RecoveryBindingAuditor.Audit(newPlan, [], []);
        Assert.True(clean.Compatible);
        Assert.True(clean.CleanFirstWrite);

        // Registration under the new plan is rejected before writing anything.
        var committer = new InMemoryBatchEvidenceCommitter();
        var coordinator = new RecoveryCoordinator(committer, new W1C2ManualClock(W1C2Fixtures.T0));
        var evidence = W1C2Fixtures.Evidence(oldAnchor, remote: "UNKNOWN");
        var rejected = await coordinator.RegisterInitialAsync(newPlan, oldAnchor, evidence, oldBatch, "first");
        Assert.False(rejected.Accepted);
        Assert.Equal("recovery_binding_mismatch", rejected.ReasonCode);
        Assert.Null(await committer.ReadStateAsync(oldAnchor.Stream, default));
        Assert.Empty(committer.Snapshot());

        // ... while the still-isolated original plan may use the same anchor.
        var accepted = await coordinator.RegisterInitialAsync(oldPlan, oldAnchor, evidence, oldBatch, "first");
        Assert.True(accepted.Accepted);
        Assert.Equal(1, accepted.Version);
    }

    [Fact]
    public async Task OldBoundDecision_IsRejectedByNewPlan_AtEveryBindingCheck()
    {
        var oldIdentity = W1C2Fixtures.Identity(mappingHash: "mapping-old", targetKey: "target-key-shared");
        var newIdentity = W1C2Fixtures.Identity(mappingHash: "mapping-new", targetKey: "target-key-shared");
        var oldTarget = PluginTarget("target-key-shared", "plugin:lethewake.v2:old-scope");
        var newTarget = PluginTarget("target-key-shared", "plugin:lethewake.v2:new-scope");
        var oldPlan = W1C2Fixtures.Plan(oldIdentity, oldTarget, "binding-old");
        var newPlan = W1C2Fixtures.Plan(newIdentity, newTarget, "binding-new");
        var oldAnchor = W1C2Fixtures.Anchor("lw_old_bound", identity: oldIdentity, target: oldTarget,
            binding: "binding-old");

        var committer = new InMemoryBatchEvidenceCommitter();
        var coordinator = new RecoveryCoordinator(committer, new W1C2ManualClock(W1C2Fixtures.T0));
        await W1C2Fixtures.CommitAppliedAsync(committer, oldAnchor,
            W1C2Fixtures.Evidence(oldAnchor, remote: "UNKNOWN"));

        var oldLedger = await W1C2Fixtures.ReviewAsync(committer, [oldAnchor]);
        var oldReview = oldLedger.Batches.Single();
        Assert.Equal(RecoveryNextAction.Recheck, oldReview.Decision.NextAction);
        Assert.NotNull(oldReview.BoundDecision);

        // Recovery query gate.
        Assert.Equal("recovery_binding_mismatch", RecoveryCoordinator.ValidateBindings(newPlan, [oldAnchor]));
        Assert.Null(RecoveryCoordinator.ValidateBindings(oldPlan, [oldAnchor]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ScanBoundAsync(newPlan, [oldAnchor]));

        // The scan of the old anchor under the old plan succeeds and stays bound.
        var pass = await coordinator.ScanBoundAsync(oldPlan, [oldAnchor]);
        Assert.Single(pass.Cursor.Snapshots);
        Assert.Throws<InvalidOperationException>(() =>
            coordinator.AdjudicateBound(newPlan, pass.Cursor, W1C2Fixtures.Context()));

        // Retry gate: a new plan cannot consume the old bound SendOriginal/Recheck decision.
        var next = W1C2Fixtures.Evidence(oldAnchor, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts());
        var wrongPlan = await coordinator.CommitWithDecisionAsync(newPlan, oldAnchor, next,
            W1C2Fixtures.Batch(oldAnchor), oldReview.BoundDecision, RecoveryNextAction.Recheck, "next");
        Assert.False(wrongPlan.Accepted);
        Assert.Equal("recovery_binding_mismatch", wrongPlan.ReasonCode);

        // Same decision under its original plan is still current and authorised.
        var rightPlan = await coordinator.CommitWithDecisionAsync(oldPlan, oldAnchor, next,
            W1C2Fixtures.Batch(oldAnchor), oldReview.BoundDecision, RecoveryNextAction.Recheck, "next");
        Assert.True(rightPlan.Accepted);
        Assert.Equal(2, rightPlan.Version);
    }

    [Fact]
    public async Task StoreBackedAudit_FindsOldWorkEvenWhenTheCurrentMappingQueryIsEmpty()
    {
        var oldIdentity = W1C2Fixtures.Identity(mappingHash: "mapping-old", targetKey: "target-key-shared");
        var newIdentity = W1C2Fixtures.Identity(mappingHash: "mapping-new", targetKey: "target-key-shared");
        var newPlan = W1C2Fixtures.Plan(newIdentity, PluginTarget("target-key-shared", "plugin:new-scope"), "binding-new");

        var store = new InventoryStore
        {
            Incompatible = true,
            Work =
            [
                new OpenWork(oldIdentity.ProjectName, oldIdentity.PipelineId, oldIdentity.MappingHash,
                    oldIdentity.TargetKey, "lw_old_label", "Batch", "Dispatched", "binding-old")
            ]
        };

        var audit = await RecoveryBindingAuditor.AuditAsync(store, newPlan);
        Assert.False(audit.Compatible);
        Assert.Equal("mapping_has_unfinished_work", audit.ReasonCode);
        Assert.False(audit.CleanFirstWrite);
        Assert.Equal("lw_old_label", Assert.Single(audit.OldWork).Label);
        Assert.Empty(audit.OpenBatches);

        // No inventory capability, but the store still reports incompatible work: never "clean".
        store.Work = [];
        var probeOnly = await RecoveryBindingAuditor.AuditAsync(store, newPlan);
        Assert.False(probeOnly.Compatible);
        Assert.Equal("mapping_has_unfinished_work", probeOnly.ReasonCode);

        // A current open batch whose Binding does not match the trusted binding is also incompatible.
        store.Incompatible = false;
        store.Current = [W1C2Fixtures.Batch(W1C2Fixtures.Anchor("lw_cur", identity: newIdentity,
            target: PluginTarget("target-key-shared", "plugin:new-scope"), binding: "binding-new")) with
        {
            Binding = "another-binding"
        }];
        var mismatch = await RecoveryBindingAuditor.AuditAsync(store, newPlan);
        Assert.False(mismatch.Compatible);
        Assert.Equal("recovery_binding_mismatch", mismatch.ReasonCode);

        store.Current = [];
        var clean = await RecoveryBindingAuditor.AuditAsync(store, newPlan);
        Assert.True(clean.Compatible);
        Assert.True(clean.CleanFirstWrite);
    }

    private sealed class InventoryStore : IRecoveryStore, IRecoveryInventory
    {
        public IReadOnlyList<OpenWork> Work { get; set; } = [];
        public IReadOnlyList<TransferBatch> Current { get; set; } = [];
        public bool Incompatible { get; set; }

        public Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult(Incompatible);

        public Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct) =>
            Task.FromResult(Current);

        public Task<IReadOnlyList<OpenWork>> ListOpenWorkAsync(string projectName, CancellationToken ct) =>
            Task.FromResult(Work);

        public Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy,
            CancellationToken ct) => throw new NotSupportedException();

        public Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}