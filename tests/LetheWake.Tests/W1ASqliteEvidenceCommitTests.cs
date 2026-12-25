using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using K = LetheWake.Tests.W1AEvidenceTestKit;

namespace LetheWake.Tests;

/// <summary>
/// W1-02 (A): the real SQLite implementation of the frozen <see cref="IBatchEvidenceStore"/> and
/// <see cref="IBatchEvidenceCommitter"/> contracts. Every test uses an independent GUID temp database;
/// results are checked against the physical file (raw SQL), not an in-memory model.
/// </summary>
public sealed class W1ASqliteEvidenceCommitTests
{
    [Fact]
    public async Task Commit_AtomicallyWritesEvidenceStageVersionAndIdempotency_OnRealSqlite()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            Assert.IsAssignableFrom<IBatchEvidenceStore>(store);
            Assert.IsAssignableFrom<IBatchEvidenceCommitter>(store);

            var identity = K.Identity;
            var stream = K.Stream(identity);
            Assert.Null(await store.ReadStateAsync(stream, default));

            var first = K.Commit(identity, 0, "key-1");
            var r1 = await store.CommitAsync(first, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, r1.Outcome);
            Assert.Equal(1, r1.Version);
            Assert.Null(r1.ConflictCode);

            var state1 = await store.ReadStateAsync(stream, default);
            Assert.NotNull(state1);
            Assert.Equal(1, state1!.Version);
            Assert.Equal(stream, state1.Stream);
            Assert.Equal(first.Evidence, state1.Evidence);
            Assert.Equal(first.Batch, state1.Batch);
            Assert.Equal(BatchStage.Dispatched, state1.Batch.Stage);
            Assert.True(state1.CommittedAtUtc > DateTimeOffset.MinValue);

            Assert.Equal([first.Evidence], await store.QueryAsync(K.Query(identity), default));
            Assert.Equal([first.Evidence], await store.ListByLabelAsync(
                identity.ProjectName, identity.PipelineId, K.Label, default));
            Assert.Equal([first.Evidence], await store.ListByPipelineAsync(
                identity.ProjectName, identity.PipelineId, default));

            // The same transaction also wrote the local transfer_batches stage read by the old IRecoveryStore.
            var legacyBatch = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
            Assert.Equal(first.Batch, legacyBatch);

            Assert.Equal(1, K.TableCount(path, "batch_evidence"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_streams"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));
            Assert.Equal(1, K.TableCount(path, "transfer_batches"));

            var second = K.Commit(identity, 1, "key-2", batchStage: BatchStage.Verified,
                evidenceStage: BatchEvidenceStage.Verified, transactionId: "txn-2");
            var r2 = await store.CommitAsync(second, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, r2.Outcome);
            Assert.Equal(2, r2.Version);

            var state2 = await store.ReadStateAsync(stream, default);
            Assert.Equal(2, state2!.Version);
            Assert.Equal(second.Evidence, state2.Evidence);
            Assert.Equal(second.Batch, state2.Batch);
            Assert.Equal(2, (await store.QueryAsync(K.Query(identity), default)).Count);
            Assert.Equal(2, K.TableCount(path, "batch_evidence"));
            Assert.Equal(2, K.TableCount(path, "batch_evidence_idempotency"));
            Assert.Equal(BatchStage.Verified,
                Assert.Single(await store.GetOpenBatchesAsync(identity, default)).Stage);

            // A brand new store/connection sees exactly the committed state (no in-memory state).
            var reopened = new SqliteStateStore(path);
            await reopened.InitializeAsync(default);
            var state3 = await reopened.ReadStateAsync(stream, default);
            Assert.Equal(2, state3!.Version);
            Assert.Equal(second.Evidence, state3.Evidence);
            Assert.Equal(second.Batch, state3.Batch);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Commit_RoundTripsNullCountsAndOffsetsVerbatim()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;

            // null counts are "not observed", not zero; a non-UTC offset must survive the JSON round trip.
            var observedAt = new DateTimeOffset(2026, 12, 20, 17, 30, 0, TimeSpan.FromHours(8));
            var evidence = K.Evidence(identity, rows: new BatchRowCounts { LoadedRows = null, FilteredRows = 0 })
                with { ObservedAtUtc = observedAt, RemoteState = "publish timeout", TransactionId = null };
            var commit = K.Commit(identity, 0, "key-1") with { Evidence = evidence };

            var result = await store.CommitAsync(commit, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
            var state = await store.ReadStateAsync(K.Stream(identity), default);
            Assert.NotNull(state);
            Assert.Equal(evidence, state!.Evidence);
            Assert.Equal(observedAt, state.Evidence.ObservedAtUtc);
            Assert.Equal(observedAt.Offset, state.Evidence.ObservedAtUtc.Offset);
            Assert.Null(state.Evidence.Rows!.LoadedRows);
            Assert.Equal(0, state.Evidence.Rows.FilteredRows);
            Assert.Null(state.Evidence.TransactionId);
            Assert.Equal("publish timeout", state.Evidence.RemoteState);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task StaleExpectedVersion_Conflict_ReturnsCurrentVersion_AndLeavesKeyReusable()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            var applied = await store.CommitAsync(K.Commit(identity, 0, "key-1"), default);
            Assert.Equal(1, applied.Version);

            var before = K.Snapshot(path);
            var stale = await store.CommitAsync(K.Commit(identity, 0, "stale-key", attempt: 2), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, stale.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, stale.ConflictCode);
            Assert.Equal(1, stale.Version);
            Assert.Equal(before, K.Snapshot(path));

            // The rejected commit consumed nothing: correcting ExpectedVersion and retrying with the same
            // idempotency key succeeds.
            var fixedCommit = K.Commit(identity, 1, "stale-key", attempt: 2);
            var retried = await store.CommitAsync(fixedCommit, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, retried.Outcome);
            Assert.Equal(2, retried.Version);
            Assert.Equal(2, (await store.ReadStateAsync(K.Stream(identity), default))!.Version);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task ExpectedVersionZero_AfterACommit_IsConflict_NotAWildcard()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            Assert.Equal(1, (await store.CommitAsync(K.Commit(identity, 0, "key-1"), default)).Version);

            var before = K.Snapshot(path);
            var result = await store.CommitAsync(K.Commit(identity, 0, "key-2", attempt: 2), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, result.ConflictCode);
            Assert.Equal(1, result.Version);
            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(identity), default))!.Version);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task FirstCommitWithNonZeroExpectedVersion_IsConflict_VersionZeroReturned()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var before = K.Snapshot(path);
            var result = await store.CommitAsync(K.Commit(K.Identity, 1, "key-1"), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, result.ConflictCode);
            Assert.Equal(0, result.Version);
            Assert.Equal(before, K.Snapshot(path));
            Assert.Null(await store.ReadStateAsync(K.Stream(K.Identity), default));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task VerbatimReplay_SameKeySameContent_IsDuplicateOfOriginalVersion_EvenAfterStreamMovedOn()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            var first = K.Commit(identity, 0, "key-1");
            Assert.Equal(1, (await store.CommitAsync(first, default)).Version);
            Assert.Equal(2, (await store.CommitAsync(K.Commit(identity, 1, "key-2", attempt: 1,
                transactionId: "txn-2"), default)).Version);

            var before = K.Snapshot(path);
            var replay = await store.CommitAsync(first, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replay.Outcome);
            Assert.Equal(1, replay.Version);
            Assert.Null(replay.ConflictCode);
            Assert.Equal(before, K.Snapshot(path));

            // Duplicate's Version is the original applied version, NOT the current latest.
            Assert.Equal(2, (await store.ReadStateAsync(K.Stream(identity), default))!.Version);

            // Same key, different content: idempotency conflict, nothing changes, current version returned.
            var changed = first with { Evidence = first.Evidence with { TransactionId = "txn-changed" } };
            var conflict = await store.CommitAsync(changed, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, conflict.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, conflict.ConflictCode);
            Assert.Equal(2, conflict.Version);
            Assert.Equal(before, K.Snapshot(path));

            // Even a changed ExpectedVersion is "different content" for the same key (contract: all fields).
            var retargeted = first with { ExpectedVersion = 1 };
            var conflict2 = await store.CommitAsync(retargeted, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, conflict2.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, conflict2.ConflictCode);
            Assert.Equal(before, K.Snapshot(path));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task SameKeyDifferentContent_IsIdempotencyConflict_WithNoStateChange()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            var first = K.Commit(identity, 0, "key-1");
            Assert.Equal(1, (await store.CommitAsync(first, default)).Version);
            var before = K.Snapshot(path);

            var changed = first with { Evidence = first.Evidence with { Attempt = 2 } };
            var result = await store.CommitAsync(changed, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, result.ConflictCode);
            Assert.Equal(1, result.Version);
            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(1, K.TableCount(path, "batch_evidence"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task TwoCommitsRacingOnSameExpectedVersion_ExactlyOneIsApplied()
    {
        var path = K.NewDatabasePath();
        try
        {
            var initial = await K.InitializedAsync(path);
            var identity = K.Identity;
            var stores = Enumerable.Range(0, 8).Select(_ => new SqliteStateStore(path)).ToArray();
            var commits = Enumerable.Range(0, 8)
                .Select(i => K.Commit(identity, 0, $"race-{i}", attempt: i + 1, transactionId: $"txn-{i}"))
                .ToArray();

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = commits.Select((commit, i) => Task.Run(async () =>
            {
                await gate.Task;
                return await stores[i].CommitAsync(commit, default);
            })).ToArray();
            gate.SetResult();
            var results = await Task.WhenAll(tasks);

            Assert.Equal(1, results.Count(r => r.Outcome == BatchEvidenceCommitOutcome.Applied));
            Assert.Equal(7, results.Count(r => r.Outcome == BatchEvidenceCommitOutcome.Conflict));
            var winner = Assert.Single(results, r => r.Outcome == BatchEvidenceCommitOutcome.Applied);
            Assert.Equal(1, winner.Version);
            Assert.All(results.Where(r => r.Outcome == BatchEvidenceCommitOutcome.Conflict), r =>
            {
                Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, r.ConflictCode);
                Assert.Equal(1, r.Version);
            });

            Assert.Equal(1, (await initial.ReadStateAsync(K.Stream(identity), default))!.Version);
            Assert.Single(await initial.QueryAsync(K.Query(identity), default));
            Assert.Equal(1, K.TableCount(path, "batch_evidence"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_streams"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));

            // The losers re-read version 1 and a fresh commit advances normally.
            Assert.Equal(BatchEvidenceCommitOutcome.Applied,
                (await stores[0].CommitAsync(K.Commit(identity, 1, "after-race", attempt: 99), default)).Outcome);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task TypedQueries_FilterByAttemptAndDigest_AndNeverSilentlyMergeContradictions()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            var first = K.Commit(identity, 0, "key-1", attempt: 1, transactionId: "txn-1");
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(first, default)).Outcome);

            var second = first with
            {
                ExpectedVersion = 1,
                IdempotencyKey = "key-2",
                Evidence = first.Evidence with { TransactionId = "txn-2" }
            };
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(second, default)).Outcome);

            var attempt2 = K.Commit(identity, 2, "key-3", attempt: 2, transactionId: "txn-3");
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(attempt2, default)).Outcome);

            Assert.Equal(3, (await store.QueryAsync(K.Query(identity), default)).Count);
            Assert.Equal(2, (await store.QueryAsync(K.Query(identity, attempt: 1), default)).Count);
            Assert.Single(await store.QueryAsync(K.Query(identity, attempt: 2), default));
            Assert.Equal(3, (await store.QueryAsync(K.Query(identity, digest: K.Digest), default)).Count);
            Assert.Empty(await store.QueryAsync(K.Query(identity, digest: "other-digest"), default));

            // Two contradicting observations of the same attempt/digest are both returned, in append order.
            var both = await store.QueryAsync(K.Query(identity, attempt: 1), default);
            Assert.Equal(["txn-1", "txn-2"], both.Select(e => e.TransactionId));

            // Attempt isolation: attempt 2's query never sees attempt 1's appends (append-only, no overwrite).
            Assert.Equal("txn-3", Assert.Single(await store.QueryAsync(K.Query(identity, attempt: 2), default)).TransactionId);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task LegacyAppend_IsUnversioned_IsolatedFromRecoveryInput_AndDoesNotMoveVersion()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            var legacy = K.Evidence(identity, attempt: 100, stage: BatchEvidenceStage.Verified,
                transactionId: "legacy-txn");

            await store.AppendAsync(legacy, default);

            Assert.Null(await store.ReadStateAsync(K.Stream(identity), default));
            Assert.Empty(await store.QueryAsync(K.Query(identity), default));
            Assert.Equal([legacy], await store.QueryUnversionedLegacyAsync(K.Query(identity), default));
            Assert.Equal([legacy], await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId, K.Label, default));
            Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(
                await store.QueryUnversionedLegacyAsync(K.Query(identity), default)));
            Assert.Equal(0, K.TableCount(path, "batch_evidence_streams"));
            Assert.Equal(0, K.TableCount(path, "batch_evidence_idempotency"));

            var first = K.Commit(identity, 0, "key-1");
            var result = await store.CommitAsync(first, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
            Assert.Equal(1, result.Version);

            Assert.Equal([first.Evidence], await store.QueryAsync(K.Query(identity), default));
            Assert.Equal([legacy], await store.QueryUnversionedLegacyAsync(K.Query(identity), default));
            Assert.Equal([legacy, first.Evidence],
                await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId, K.Label, default));

            // Appending legacy after a commit never changes the version and never enters QueryAsync.
            await store.AppendAsync(legacy, default);
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(identity), default))!.Version);
            Assert.Single(await store.QueryAsync(K.Query(identity), default));
            Assert.Equal(2, (await store.QueryUnversionedLegacyAsync(K.Query(identity), default)).Count);
            Assert.Equal(3, (await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId, K.Label, default)).Count);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task LegacyBatchAndWatermark_AreNotVersionedState_FirstCommitStartsAtOne()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            await store.SaveWatermarkAsync(identity.ProjectName, identity.TableName,
                new SyncWatermark(K.At, 1000, K.At), default);
            await store.RecordBatchAsync(identity, K.Batch(BatchStage.Dispatched), default);

            Assert.Null(await store.ReadStateAsync(K.Stream(identity), default));
            Assert.Empty(await store.QueryAsync(K.Query(identity), default));

            var commit = K.Commit(identity, 0, "key-1", batchStage: BatchStage.Verified,
                evidenceStage: BatchEvidenceStage.Verified);
            var result = await store.CommitAsync(commit, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
            Assert.Equal(1, result.Version);
            Assert.Equal(K.At, (await store.GetWatermarkAsync(identity.ProjectName, identity.TableName, default))!.UpdatedAtUtc);
            Assert.Equal(BatchStage.Verified, Assert.Single(await store.GetOpenBatchesAsync(identity, default)).Stage);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task SameProjectPipelineLabel_AcrossMappingsAndTargets_IsIsolated_InRealSqlite()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var mappingB = K.OtherMappingIdentity;
            var targetC = K.OtherTargetIdentity;

            Assert.NotEqual(K.Identity.MappingHash, mappingB.MappingHash);
            Assert.NotEqual(K.Identity.TargetKey, targetC.TargetKey);

            Assert.Equal(1, (await store.CommitAsync(K.Commit(K.Identity, 0, "key-a"), default)).Version);
            Assert.Equal(1, (await store.CommitAsync(K.Commit(mappingB, 0, "key-b"), default)).Version);
            Assert.Equal(1, (await store.CommitAsync(K.Commit(targetC, 0, "key-c"), default)).Version);

            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(K.Identity), default))!.Version);
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(mappingB), default))!.Version);
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(targetC), default))!.Version);

            Assert.Equal(K.Identity.MappingHash, (await store.ReadStateAsync(K.Stream(K.Identity), default))!.Evidence.MappingHash);
            Assert.Equal("map-hash-02", (await store.ReadStateAsync(K.Stream(mappingB), default))!.Evidence.MappingHash);
            Assert.Equal(K.Identity.TargetKey, (await store.ReadStateAsync(K.Stream(K.Identity), default))!.Evidence.TargetKey);
            Assert.Equal(targetC.TargetKey, (await store.ReadStateAsync(K.Stream(targetC), default))!.Evidence.TargetKey);

            Assert.Equal([K.Evidence(K.Identity)], await store.QueryAsync(K.Query(K.Identity), default));
            Assert.Equal([K.Evidence(mappingB)], await store.QueryAsync(K.Query(mappingB), default));
            Assert.Equal([K.Evidence(targetC)], await store.QueryAsync(K.Query(targetC), default));

            // History view deliberately spans streams (same project/pipeline/label) and is not recovery input.
            Assert.Equal(3, (await store.ListByLabelAsync(
                K.Identity.ProjectName, K.Identity.PipelineId, K.Label, default)).Count);

            // The legacy batch table is now stream-scoped too: all three same-label rows coexist, and each
            // identity's old IRecoveryStore read sees only its own local stage.
            Assert.Equal(3, K.TableCount(path, "transfer_batches"));
            foreach (var identity in new[] { K.Identity, mappingB, targetC })
            {
                var batch = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
                Assert.Equal(K.Label, batch.Label);
            }

            var mappingRowMapping = K.ScalarText(path,
                "SELECT mapping FROM transfer_batches WHERE label = '" + K.Label + "' AND mapping = 'map-hash-02'");
            Assert.Equal("map-hash-02", mappingRowMapping);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task ValidationRejections_AreZeroPollution_AndDoNotConsumeTheKey()
    {
        var mutations = new (string Name, Func<BatchEvidenceCommit, BatchEvidenceCommit> Mutate, string Code)[]
        {
            ("wrong-target", commit => commit with { ExpectedTarget = K.Target(K.OtherTargetIdentity) }, BatchEvidenceCommitCodes.IdentityMismatch),
            ("batch-label-mismatch", commit => commit with { Batch = commit.Batch with { Label = "another-label" } }, BatchEvidenceCommitCodes.IdentityMismatch),
            ("range-mismatch", commit => commit with { Evidence = commit.Evidence with { Range = commit.Evidence.Range with { ExpectedRows = 99 } } }, BatchEvidenceCommitCodes.IdentityMismatch),
            ("project-mismatch", commit => commit with { Evidence = commit.Evidence with { ProjectName = "other-project" } }, BatchEvidenceCommitCodes.IdentityMismatch),
            ("format-version", commit => commit with { FormatVersion = 2 }, BatchEvidenceCommitCodes.FormatUnsupported),
            ("blank-key", commit => commit with { IdempotencyKey = "  " }, BatchEvidenceCommitCodes.Invalid),
            ("negative-expected", commit => commit with { ExpectedVersion = -1 }, BatchEvidenceCommitCodes.Invalid)
        };

        foreach (var (name, mutate, code) in mutations)
        {
            var path = K.NewDatabasePath();
            try
            {
                var store = await K.InitializedAsync(path);
                var valid = K.Commit(K.Identity, 0, "the-key");
                var invalid = mutate(valid);
                var before = K.Snapshot(path);

                var rejected = await store.CommitAsync(invalid, default);
                Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejected.Outcome);
                Assert.Equal(code, rejected.ConflictCode);
                Assert.Equal(0, rejected.Version);
                Assert.Equal(before, K.Snapshot(path));
                Assert.Equal(0, K.TableCount(path, "batch_evidence"));
                Assert.Equal(0, K.TableCount(path, "batch_evidence_streams"));
                Assert.Equal(0, K.TableCount(path, "batch_evidence_idempotency"));

                // Same key, correctly bound again: the rejected attempt consumed nothing.
                var retried = await store.CommitAsync(valid, default);
                Assert.True(retried.Outcome == BatchEvidenceCommitOutcome.Applied,
                    $"{name}: expected the rejected commit's idempotency key to remain reusable, got {retried.Outcome}.");
                Assert.Equal(1, retried.Version);
            }
            finally
            {
                K.Cleanup(path);
            }
        }
    }

    [Fact]
    public async Task ValidationRejection_WithExistingStream_ReturnsCurrentVersion()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            Assert.Equal(1, (await store.CommitAsync(K.Commit(identity, 0, "key-1"), default)).Version);
            var before = K.Snapshot(path);

            var invalid = K.Commit(identity, 0, "key-2", attempt: 2) with
            {
                ExpectedTarget = K.Target(K.OtherTargetIdentity)
            };
            var result = await store.CommitAsync(invalid, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
            Assert.Equal(1, result.Version);
            Assert.Equal(before, K.Snapshot(path));

            var validAgain = await store.CommitAsync(K.Commit(identity, 1, "key-2", attempt: 2), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, validAgain.Outcome);
            Assert.Equal(2, validAgain.Version);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Commit_HonoursCancellation_WithoutStateChange_AndKeyStaysReusable()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var commit = K.Commit(K.Identity, 0, "key-1");
            var before = K.Snapshot(path);

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitAsync(commit, cts.Token));
            }

            Assert.Equal(before, K.Snapshot(path));

            // Cancel after every write but before Commit: the transaction rolls back, including idempotency.
            using (var cts = new CancellationTokenSource())
            {
                SqliteEvidenceFaults.Hook = point =>
                {
                    if (point == SqliteEvidenceFaults.AfterApply)
                    {
                        cts.Cancel();
                    }

                    return null;
                };
                try
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitAsync(commit, cts.Token));
                }
                finally
                {
                    SqliteEvidenceFaults.Hook = null;
                }
            }

            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(0, K.TableCount(path, "batch_evidence"));
            Assert.Equal(0, K.TableCount(path, "batch_evidence_idempotency"));

            var applied = await store.CommitAsync(commit, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
            Assert.Equal(1, applied.Version);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task InjectedFault_AfterWrites_RollsBackEveryTable_ThenSameKeyRetryApplies()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            Assert.Equal(1, (await store.CommitAsync(K.Commit(identity, 0, "key-1"), default)).Version);
            var before = K.Snapshot(path);

            var next = K.Commit(identity, 1, "key-2", attempt: 2, batchStage: BatchStage.Verified,
                evidenceStage: BatchEvidenceStage.Verified, transactionId: "txn-2");
            SqliteEvidenceFaults.Hook = point => point == SqliteEvidenceFaults.AfterApply
                ? new IOException("simulated_commit_interruption")
                : null;
            try
            {
                await Assert.ThrowsAsync<IOException>(() => store.CommitAsync(next, default));
            }
            finally
            {
                SqliteEvidenceFaults.Hook = null;
            }

            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(identity), default))!.Version);
            Assert.Single(await store.QueryAsync(K.Query(identity), default));
            Assert.Equal(1, K.TableCount(path, "batch_evidence"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));

            var retried = await store.CommitAsync(next, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, retried.Outcome);
            Assert.Equal(2, retried.Version);
            var state = await store.ReadStateAsync(K.Stream(identity), default);
            Assert.Equal(2, state!.Version);
            Assert.Equal(BatchStage.Verified, state.Batch.Stage);
            Assert.Equal(BatchEvidenceStage.Verified, state.Evidence.Stage);
            Assert.Equal(2, K.TableCount(path, "batch_evidence"));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task InjectedFault_BeforeAnyWrite_LeavesStateUnchanged()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var before = K.Snapshot(path);
            SqliteEvidenceFaults.Hook = point => point == SqliteEvidenceFaults.BeforeApply
                ? new IOException("simulated_pre_write_interruption")
                : null;
            try
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    store.CommitAsync(K.Commit(K.Identity, 0, "key-1"), default));
            }
            finally
            {
                SqliteEvidenceFaults.Hook = null;
            }

            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(BatchEvidenceCommitOutcome.Applied,
                (await store.CommitAsync(K.Commit(K.Identity, 0, "key-1"), default)).Outcome);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Queries_AreScopedByAllFiveIdentityFields_AndLabelIsExactNotSuffix()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            Assert.Equal(1, (await store.CommitAsync(K.Commit(identity, 0, "key-a"), default)).Version);

            // A label with the same suffix but a different full value must never match.
            var collidingLabel = "lw_collision_" + K.Label[^16..];
            Assert.NotEqual(K.Label, collidingLabel);
            var colliding = K.Commit(identity, 0, "key-b", label: collidingLabel);
            Assert.Equal(1, (await store.CommitAsync(colliding, default)).Version);

            Assert.Single(await store.QueryAsync(K.Query(identity), default));
            Assert.Single(await store.QueryAsync(K.Query(identity, label: collidingLabel), default));
            Assert.Single(await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId,
                K.Label, default));
            Assert.Single(await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId,
                collidingLabel, default));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task UncommittedTransactionClosedWithoutCommit_RollsBack_AndReopenSeesOnlyCommittedState()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            Assert.Equal(1, (await store.CommitAsync(K.Commit(identity, 0, "key-1"), default)).Version);
            var before = K.Snapshot(path);

            // A second connection writes a would-be version-2 observation and then the connection goes
            // away without COMMIT (the same on-disk outcome as a process interruption mid-transaction).
            using (var raw = K.OpenRaw(path))
            {
                raw.CreateFunction(SqliteSqlWriter.WriteFenceFunction, static () => 1L);
                var tx = raw.BeginTransaction(deferred: false);
                using (var cmd = raw.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO batch_evidence(project,pipeline,mapping,target,label,attempt,digest,versioned,stream_version,evidence_json,batch_json,committed_at_utc,appended_at_utc) " +
                        "VALUES($project,$pipeline,$mapping,$target,$label,2,$digest,1,2,'{}',NULL,$now,$now)";
                    cmd.Parameters.AddWithValue("$project", identity.ProjectName);
                    cmd.Parameters.AddWithValue("$pipeline", identity.PipelineId);
                    cmd.Parameters.AddWithValue("$mapping", identity.MappingHash);
                    cmd.Parameters.AddWithValue("$target", identity.TargetKey);
                    cmd.Parameters.AddWithValue("$label", K.Label);
                    cmd.Parameters.AddWithValue("$digest", K.Digest);
                    cmd.Parameters.AddWithValue("$now", K.At.ToString("O"));
                    Assert.Equal(1, cmd.ExecuteNonQuery());
                }

                // Dispose without Commit => SQLite rolls the whole transaction back.
                tx.Dispose();
            }

            Assert.Equal(before, K.Snapshot(path));
            var reopened = new SqliteStateStore(path);
            await reopened.InitializeAsync(default);
            var state = await reopened.ReadStateAsync(K.Stream(identity), default);
            Assert.Equal(1, state!.Version);
            Assert.Single(await reopened.QueryAsync(K.Query(identity), default));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));
        }
        finally
        {
            K.Cleanup(path);
        }
    }
}