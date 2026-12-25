using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;
using K = LetheWake.Tests.W1AEvidenceTestKit;

namespace LetheWake.Tests;

/// <summary>
/// W1-01 zero-pollution proof on a real SQLite file, through the frozen trusted entry
/// <see cref="ExecutionSnapshot.Create(LetheWakeConfig)"/> → <c>Bind(...)</c> only. Two snapshots of the
/// official sample differ only in a plugin Directory (same TargetKey, different MappingHash/TargetScope).
/// A cross-directory commit and the R4 mixed identity/target shape are both rejected; the complete
/// on-disk snapshot (rows, labels, version, watermark, pending todo, idempotency table) is byte-identical
/// before and after, and the rejected idempotency keys remain usable with the correct binding.
/// </summary>
public sealed class W1ASqliteEvidenceW1_01ZeroPollutionTests
{
    private const string Label = "lw_w101_00000000000000000000000000000001_57a329733ae5c190_0_754afd0cb04cbed5";

    [Fact]
    public async Task CrossDirectoryCommits_AreRejected_WithZeroSqlitePollution_AndKeysRemainReusable()
    {
        var path = K.NewDatabasePath();
        try
        {
            var repoRoot = K.FindRepoRoot();
            var configPath = Path.Combine(repoRoot, "samples", "plugins", "lethewake.v2.json");
            var original = File.ReadAllText(configPath);
            var configA = ConfigDocument.Parse(original, configPath);
            var configB = ConfigDocument.Parse(original.Replace("./output", "./another-output"), configPath);

            var snapshotA = ExecutionSnapshot.Create(configA);
            var snapshotB = ExecutionSnapshot.Create(configB);
            Assert.Equal(1, snapshotA.TableCount);
            Assert.Equal(1, snapshotB.TableCount);
            var bindingA = snapshotA.Bind(0);
            var bindingB = snapshotB.Bind(0);

            // Same logical pipeline and the same physical TargetKey, different directory scope/mapping.
            Assert.NotEqual(bindingA.MappingHash, bindingB.MappingHash);
            Assert.Equal(bindingA.TargetKey, bindingB.TargetKey);
            Assert.NotEqual(bindingA.TargetScope, bindingB.TargetScope);
            Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, bindingA.ExpectedTarget.TargetScopeKind);
            Assert.Equal(bindingA.TargetScope, bindingA.ExpectedTarget.TargetScope);

            // The trusted binding compare rejects the old work against the new snapshot (and accepts itself).
            var oldAgainstNew = bindingB.Check(ExecutionBindingReference.FromIdentity(bindingA.Identity));
            Assert.True(oldAgainstNew.IsMismatch);
            Assert.Equal(ExecutionBindingCodes.MappingMismatch, oldAgainstNew.Code);
            Assert.True(bindingA.Check(ExecutionBindingReference.FromIdentity(bindingA.Identity)).IsSame);
            Assert.True(snapshotA.Bind(0).Check(ExecutionBindingReference.FromIdentity(bindingA.Identity)).IsSame);

            var store = await K.InitializedAsync(path);
            var initial = Commit(bindingA, expectedVersion: 0, key: "w101-key-initial", attempt: 1);
            var first = await store.CommitAsync(initial, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
            Assert.Equal(1, first.Version);

            await store.SaveWatermarkAsync(bindingA.Identity.ProjectName, bindingA.Identity.TableName,
                new SyncWatermark(K.At, 1234, K.At), default);
            await store.SaveOperationAsync(bindingA.Identity,
                new PendingOperation("w101-op", OperationKind.Refresh, "w101-refresh"), default);

            var before = K.Snapshot(path);
            var countsBefore = K.Counts(path);
            var watermarkBefore = await store.GetWatermarkAsync(
                bindingA.Identity.ProjectName, bindingA.Identity.TableName, default);
            var pendingBefore = await store.GetPendingAsync(bindingA.Identity, default);
            Assert.NotNull(watermarkBefore);
            Assert.Single(pendingBefore);
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_streams"));
            Assert.Equal(1, K.TableCount(path, "transfer_batches"));

            // 1. Cross-directory attempt: the new snapshot's trusted identity/target with the old evidence.
            //    ValidateCommit must reject it as an identity mismatch; nothing may be written.
            var staleFromNewScope = Commit(bindingB, expectedVersion: 0, key: "w101-cross-dir-key", attempt: 1,
                evidenceOverride: initial.Evidence, batchOverride: initial.Batch);
            var rejectedCross = await store.CommitAsync(staleFromNewScope, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejectedCross.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, rejectedCross.ConflictCode);
            Assert.Equal(0, rejectedCross.Version);
            var afterCross = K.Snapshot(path);
            Assert.Equal(before, afterCross);
            var countsAfterCross = K.Counts(path);

            // 2. The reverse direction: the old binding's identity/target with evidence built for the new
            //    (directory-changed) scope is rejected on its MappingHash; nothing is written either.
            var staleOnOldScope = new BatchEvidenceCommit
            {
                Identity = bindingA.Identity,
                Batch = Batch(),
                Evidence = Evidence(bindingB, 1) with { TransactionId = "txn-stale-scope" },
                ExpectedTarget = bindingA.ExpectedTarget,
                ExpectedVersion = 1,
                IdempotencyKey = "w101-stale-evidence-key"
            };
            var rejectedStaleEvidence = await store.CommitAsync(staleOnOldScope, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejectedStaleEvidence.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, rejectedStaleEvidence.ConflictCode);
            Assert.Equal(1, rejectedStaleEvidence.Version);
            var afterStaleEvidence = K.Snapshot(path);
            Assert.Equal(before, afterStaleEvidence);

            // 2b. The persisted old work is visible through IRecoveryInventory and is a Mismatch against
            //     the new binding (same TargetKey, different MappingHash), so it is never a clean first write.
            var openWork = await ((IRecoveryInventory)store).ListOpenWorkAsync(bindingA.Identity.ProjectName, default);
            var oldWork = Assert.Single(openWork, item => item.Kind == "Batch" && item.Label == Label);
            var oldWorkReference = new ExecutionBindingReference
            {
                ProjectName = oldWork.ProjectName,
                PipelineId = oldWork.PipelineId,
                MappingHash = oldWork.MappingHash,
                TargetKey = oldWork.TargetKey
            };
            Assert.True(bindingB.Check(oldWorkReference).IsMismatch);
            Assert.Equal(ExecutionBindingCodes.MappingMismatch, bindingB.Check(oldWorkReference).Code);
            Assert.True(bindingB.Check(ExecutionBindingReference.FromEvidence(initial.Evidence)).IsMismatch);

            // 3. Re-read readings after both rejections: all exactly as before.
            Assert.Equal(countsBefore, K.Counts(path));
            Assert.Equal(watermarkBefore, await store.GetWatermarkAsync(
                bindingA.Identity.ProjectName, bindingA.Identity.TableName, default));
            Assert.Equal(pendingBefore, await store.GetPendingAsync(bindingA.Identity, default));
            Assert.Equal(1, (await store.ReadStateAsync(bindingA.Stream(Label), default))!.Version);
            Assert.Single(await store.QueryAsync(QueryFor(bindingA), default));
            Assert.Empty(await store.QueryAsync(QueryFor(bindingB), default));
            Assert.Null(await store.ReadStateAsync(bindingB.Stream(Label), default));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_streams"));
            Assert.Single(await store.ListByLabelAsync(
                bindingA.Identity.ProjectName, bindingA.Identity.PipelineId, Label, default));

            // 4. The rejected idempotency key was never consumed: retry the SAME key with a correctly
            //    bound commit (old snapshot's own identity/target). It must apply and advance version 1 → 2.
            var corrected = Commit(bindingA, expectedVersion: 1, key: "w101-cross-dir-key", attempt: 2);
            var applied = await store.CommitAsync(corrected, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
            Assert.Equal(2, applied.Version);
            Assert.Equal(2, (await store.ReadStateAsync(bindingA.Stream(Label), default))!.Version);

            // 5. The other directory's own stream is a separate legitimate version-1 stream (same label,
            //    same TargetKey, different MappingHash): the old rejection did not poison it either.
            var validNew = Commit(bindingB, expectedVersion: 0, key: "w101-key-new-scope", attempt: 1);
            var appliedNew = await store.CommitAsync(validNew, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedNew.Outcome);
            Assert.Equal(1, appliedNew.Version);
            Assert.Equal(2, (await store.ReadStateAsync(bindingA.Stream(Label), default))!.Version);
            Assert.Equal(1, (await store.ReadStateAsync(bindingB.Stream(Label), default))!.Version);
            // History spans both mapping streams: 1 initial + 1 corrected (A) + 1 new scope (B) = 3.
            Assert.Equal(3, (await store.ListByLabelAsync(
                bindingA.Identity.ProjectName, bindingA.Identity.PipelineId, Label, default)).Count);
            Assert.Equal(2, (await store.QueryAsync(QueryFor(bindingA), default)).Count);
            Assert.Single(await store.QueryAsync(QueryFor(bindingB), default));

            // 6. The other rejected key is reusable too, still on the original binding (version 2 → 3).
            var correctedStale = Commit(bindingA, expectedVersion: 2, key: "w101-stale-evidence-key", attempt: 3);
            var appliedStale = await store.CommitAsync(correctedStale, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedStale.Outcome);
            Assert.Equal(3, appliedStale.Version);

            K.WriteProof("w1a-w1-01-zero-pollution.json", new
            {
                runId = "w1-20261220-01",
                package = "02-A",
                config = "samples/plugins/lethewake.v2.json",
                label = Label,
                oldMappingHash = bindingA.MappingHash,
                newMappingHash = bindingB.MappingHash,
                oldTargetKey = bindingA.TargetKey,
                newTargetKey = bindingB.TargetKey,
                oldTargetScope = bindingA.TargetScope,
                newTargetScope = bindingB.TargetScope,
                snapshotBeforeSha256 = K.Sha256(before),
                snapshotAfterCrossDirectoryRejectSha256 = K.Sha256(afterCross),
                snapshotAfterStaleEvidenceRejectSha256 = K.Sha256(afterStaleEvidence),
                snapshotsIdentical = before == afterCross && before == afterStaleEvidence,
                countsBefore = countsBefore,
                countsAfterReject = countsAfterCross,
                crossDirectoryReject = new { rejectedCross.Outcome, rejectedCross.ConflictCode, rejectedCross.Version },
                staleEvidenceReject = new { rejectedStaleEvidence.Outcome, rejectedStaleEvidence.ConflictCode, rejectedStaleEvidence.Version },
                watermarkLastSequence = watermarkBefore!.LastSequence,
                pendingCount = pendingBefore.Count,
                idempotencyRowsBefore = 1,
                oldStreamVersionBefore = 1,
                newStreamVersionAfterReject = (long?)null,
                reusedKeyAfterCorrectBinding = new { outcome = applied.Outcome, version = applied.Version },
                otherScopeCommit = new { outcome = appliedNew.Outcome, version = appliedNew.Version },
                secondRejectedKeyReused = new { outcome = appliedStale.Outcome, version = appliedStale.Version }
            });
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    private static BatchRange Range() => new()
    {
        Split = "s0", Ordinal = 0, ExpectedRows = 25
    };

    private static TransferBatch Batch() =>
        new(Label, "w101-run", SyncMode.Full, "s0", 0, K.Digest, 25, null, null, BatchStage.Dispatched)
        {
            Binding = "binding-w101"
        };

    private static BatchEvidence Evidence(ExecutionPlanBinding binding, int attempt, string transactionId = "txn-1")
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
            Label = Label,
            Digest = K.Digest,
            Range = Range(),
            Attempt = attempt,
            Stage = BatchEvidenceStage.Observed,
            Source = BatchEvidenceSource.LoadStateQuery,
            ObservedAtUtc = K.At,
            RemoteState = "VISIBLE",
            TransactionId = transactionId,
            Rows = new BatchRowCounts { LoadedRows = 25, FilteredRows = 0 }
        };
    }

    private static BatchEvidenceCommit Commit(
        ExecutionPlanBinding binding,
        long expectedVersion,
        string key,
        int attempt,
        BatchEvidence? evidenceOverride = null,
        TransferBatch? batchOverride = null) => new()
    {
        Identity = binding.Identity,
        Batch = batchOverride ?? Batch() with { },
        Evidence = evidenceOverride ?? Evidence(binding, attempt),
        ExpectedTarget = binding.ExpectedTarget,
        ExpectedVersion = expectedVersion,
        IdempotencyKey = key
    };

    private static BatchEvidenceQuery QueryFor(ExecutionPlanBinding binding) => new()
    {
        ProjectName = binding.Identity.ProjectName,
        PipelineId = binding.Identity.PipelineId,
        MappingHash = binding.Identity.MappingHash,
        TargetKey = binding.Identity.TargetKey,
        Label = Label
    };
}
