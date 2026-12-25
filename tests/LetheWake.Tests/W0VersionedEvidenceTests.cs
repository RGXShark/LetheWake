using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W0-R3/02: versioned evidence versus unversioned legacy evidence. These tests exercise only the
/// in-memory stand-in (no SQLite, no WAL, no W1 recovery logic). The key invariant is that
/// <see cref="IBatchEvidenceCommitter.QueryAsync"/> is a recovery input fed ONLY by successful
/// versioned commits, while <see cref="IBatchEvidenceStore.AppendAsync"/> observations remain
/// visible in the append-only history and through <see cref="IBatchEvidenceCommitter.QueryUnversionedLegacyAsync"/>.
/// </summary>
public sealed class W0VersionedEvidenceTests
{
    private const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    private const string TargetInstance = "doris-a";
    private const string TargetDatabase = "ods_mfg";
    private const string TargetTable = "ods_mes_work_order";
    private const string BaselineEmpty = "empty";
    private const string BaselineVersioned = "versioned";
    private const string BaselineLegacyOnly = "legacy-only";

    private static readonly DateTimeOffset s_at = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    // PipelineIdentity.TableName is the pipeline's logical name, NOT the physical target table.
    private static readonly PipelineIdentity s_identity =
        new("proj-a", "orders-01", "map-hash-01", "target-key-01", "mes_work_order");

    private static readonly BatchRange s_range = new()
    {
        Split = "split-4", Ordinal = 4, ExpectedRows = 50000, SourceRowEnd = 200000
    };

    [Fact]
    public async Task CommitThenLegacyAppend_IsolatesRecoveryQuery_KeepsVersion_AndLeavesBoundDecisionCurrent()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var commit = Commit(0, "b-commit-1");

        var applied = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(1, applied.Version);

        var stateBefore = await committer.ReadStateAsync(Stream(), default);
        Assert.NotNull(stateBefore);
        var bound = Bind(stateBefore!);
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(bound, stateBefore));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, stateBefore));

        var versionedBefore = await committer.QueryAsync(Query(), default);
        Assert.Equal([commit.Evidence], versionedBefore);
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(), default));
        Assert.False(BatchEvidenceCommitRules.RequiresLegacyVerification(
            await committer.QueryUnversionedLegacyAsync(Query(), default)));

        // Counterexample B: an independently appended ABORTED observation of the same stream/attempt/digest.
        var aborted = commit.Evidence with { RemoteState = "ABORTED", TransactionId = "txn-2" };
        await committer.AppendAsync(aborted, default);

        var stateAfter = await committer.ReadStateAsync(Stream(), default);
        Assert.Equal(stateBefore, stateAfter);
        Assert.Equal(1, stateAfter!.Version);
        Assert.Equal("VISIBLE", stateAfter.Evidence.RemoteState);
        Assert.Equal(BatchStage.Dispatched, stateAfter.Batch.Stage);
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(bound, stateAfter));

        // The recovery-input query is still exactly the single versioned VISIBLE commit.
        var versionedAfter = await committer.QueryAsync(Query(), default);
        Assert.Equal(versionedBefore, versionedAfter);
        Assert.Single(versionedAfter);
        Assert.Equal("VISIBLE", versionedAfter[0].RemoteState);

        // The legacy observation is still observable as legacy and requires conservative verification.
        var legacyAfter = await committer.QueryUnversionedLegacyAsync(Query(), default);
        Assert.Equal([aborted], legacyAfter);
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(legacyAfter));

        // History views include both records in append order.
        Assert.Equal([commit.Evidence, aborted], committer.Snapshot());
        Assert.Equal([commit.Evidence, aborted],
            await committer.ListByLabelAsync(s_identity.ProjectName, s_identity.PipelineId, Label, default));
        Assert.Equal([commit.Evidence, aborted],
            await committer.ListByPipelineAsync(s_identity.ProjectName, s_identity.PipelineId, default));

        // Only a new versioned commit advances the stream and makes the v1 decision stale.
        var second = Commit(1, "b-commit-2", attempt: 2, transactionId: "txn-3");
        var appliedSecond = await committer.CommitAsync(second, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedSecond.Outcome);
        Assert.Equal(2, appliedSecond.Version);
        var state2 = await committer.ReadStateAsync(Stream(), default);
        Assert.Equal(2, state2!.Version);
        Assert.False(BatchEvidenceCommitRules.IsDecisionCurrent(bound, state2));
        Assert.Equal([commit.Evidence, second.Evidence], await committer.QueryAsync(Query(), default));
        Assert.Equal([aborted], await committer.QueryUnversionedLegacyAsync(Query(), default));

        // Earlier returned snapshots are not mutated by later commits.
        Assert.Single(versionedBefore);
        Assert.Equal([commit.Evidence, aborted, second.Evidence], committer.Snapshot());
    }

    [Fact]
    public async Task LegacyAppendBeforeFirstCommit_RemainsDetectable_BeforeAndAfterFirstVersionedWrite()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var legacy = Evidence(attempt: 1, transactionId: "legacy-txn", remoteState: "ABORTED");
        await committer.AppendAsync(legacy, default);

        var stateBefore = await committer.ReadStateAsync(Stream(), default);
        Assert.Null(stateBefore);
        Assert.True(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(stateBefore));
        Assert.Empty(await committer.QueryAsync(Query(), default));

        var legacyBefore = await committer.QueryUnversionedLegacyAsync(Query(), default);
        Assert.Equal([legacy], legacyBefore);
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(legacyBefore));

        // QueryUnversionedLegacyAsync applies the complete typed query, including Attempt and Digest.
        Assert.Equal([legacy], await committer.QueryUnversionedLegacyAsync(Query(attempt: 1, digest: Digest), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(attempt: 2), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(digest: "other-digest"), default));

        var first = Commit(0, "after-legacy-1", attempt: 2, transactionId: "txn-2");
        var applied = await committer.CommitAsync(first, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(1, applied.Version);

        var stateAfter = await committer.ReadStateAsync(Stream(), default);
        Assert.NotNull(stateAfter);
        Assert.Equal(1, stateAfter!.Version);
        Assert.False(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(stateAfter));
        Assert.Equal([first.Evidence], await committer.QueryAsync(Query(), default));

        // Isolation is not deletion: the legacy observation stays discoverable and still requires review.
        var legacyAfter = await committer.QueryUnversionedLegacyAsync(Query(), default);
        Assert.Equal([legacy], legacyAfter);
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(legacyAfter));
        Assert.Equal([legacy, first.Evidence], committer.Snapshot());

        var second = Commit(1, "after-legacy-2", attempt: 3, transactionId: "txn-3");
        Assert.Equal(2, (await committer.CommitAsync(second, default)).Version);
        Assert.Equal([first.Evidence, second.Evidence], await committer.QueryAsync(Query(), default));
        Assert.Equal([legacy], await committer.QueryUnversionedLegacyAsync(Query(), default));
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(
            await committer.QueryUnversionedLegacyAsync(Query(), default)));
    }

    [Fact]
    public async Task Commit_AcceptsPhysicalTargetTableDifferentFromPipelineIdentityTableName()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var commit = Commit(0, "physical-target");

        Assert.NotEqual(s_identity.TableName, commit.ExpectedTarget.TargetTable);
        Assert.NotEqual(s_identity.TableName, commit.Evidence.TargetTable);
        Assert.Equal(TargetTable, commit.Evidence.TargetTable);

        var result = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);
        var state = await committer.ReadStateAsync(Stream(), default);
        Assert.Equal(TargetTable, state!.Evidence.TargetTable);
        Assert.Equal(TargetInstance, state.Evidence.TargetInstance);
        Assert.Equal(TargetDatabase, state.Evidence.TargetDatabase);
    }

    [Theory]
    [InlineData("evidence-instance")]
    [InlineData("evidence-database")]
    [InlineData("evidence-table")]
    [InlineData("evidence-targetkey")]
    [InlineData("expected-instance")]
    [InlineData("expected-database")]
    [InlineData("expected-table")]
    [InlineData("expected-targetkey")]
    public async Task WrongTarget_IsRejected_WithoutPollutingAnyView(string mutation)
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await committer.CommitAsync(Commit(0, "seed"), default)).Outcome);
        var before = await ReadViewsAsync(committer);

        var candidate = Commit(1, "wrong-" + mutation, attempt: 2, transactionId: "txn-wrong");
        var invalid = mutation switch
        {
            "evidence-instance" => candidate with
            {
                Evidence = candidate.Evidence with { TargetInstance = "other-doris" }
            },
            "evidence-database" => candidate with
            {
                Evidence = candidate.Evidence with { TargetDatabase = "other_db" }
            },
            "evidence-table" => candidate with
            {
                // The old, wrong rule accepted this because it compared TargetTable with Identity.TableName.
                Evidence = candidate.Evidence with { TargetTable = s_identity.TableName }
            },
            "evidence-targetkey" => candidate with
            {
                Evidence = candidate.Evidence with { TargetKey = "other-target-key" }
            },
            "expected-instance" => candidate with
            {
                ExpectedTarget = candidate.ExpectedTarget with { TargetInstance = "other-doris" }
            },
            "expected-database" => candidate with
            {
                ExpectedTarget = candidate.ExpectedTarget with { TargetDatabase = "other_db" }
            },
            "expected-table" => candidate with
            {
                ExpectedTarget = candidate.ExpectedTarget with { TargetTable = s_identity.TableName }
            },
            "expected-targetkey" => candidate with
            {
                ExpectedTarget = candidate.ExpectedTarget with { TargetKey = "other-target-key" }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        committer.FaultBeforeApply = _ => throw new InvalidOperationException("fault_hook_must_not_run_on_invalid_commit");
        var result = await committer.CommitAsync(invalid, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
        Assert.Equal(1, result.Version);
        await AssertViewsUnchangedAsync(committer, before);

        // The rejected attempt must also leave the idempotency table clean.
        committer.FaultBeforeApply = null;
        var next = await committer.CommitAsync(Commit(1, "after-wrong-" + mutation, attempt: 2), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, next.Outcome);
        Assert.Equal(2, next.Version);
    }

    [Fact]
    public async Task WrongTarget_OnFreshStream_IsConflictWithZeroKnownVersion_AndCreatesNoState()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var invalid = Commit(0, "bad-first") with
        {
            Evidence = Evidence(attempt: 1) with { TargetInstance = "other-doris" }
        };

        var result = await committer.CommitAsync(invalid, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
        Assert.Equal(0, result.Version);
        Assert.Null(await committer.ReadStateAsync(Stream(), default));
        Assert.Empty(await committer.QueryAsync(Query(), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(), default));
        Assert.Empty(committer.Snapshot());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(2L)]
    public async Task WrongExpectedVersion_IsVersionConflict_AndLeavesAllViewsUnchanged(long expectedVersion)
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(1, (await committer.CommitAsync(Commit(0, "version-seed"), default)).Version);
        var before = await ReadViewsAsync(committer);

        committer.FaultBeforeApply = _ => throw new InvalidOperationException("fault_hook_must_not_run_on_stale_commit");
        var result = await committer.CommitAsync(
            Commit(expectedVersion, "version-conflict-" + expectedVersion, attempt: 2, transactionId: "txn-stale"), default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, result.ConflictCode);
        Assert.Equal(1, result.Version);
        await AssertViewsUnchangedAsync(committer, before);

        committer.FaultBeforeApply = null;
        var next = await committer.CommitAsync(
            Commit(1, "version-after-conflict-" + expectedVersion, attempt: 2), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, next.Outcome);
        Assert.Equal(2, next.Version);
    }

    [Fact]
    public async Task FaultBeforeApply_LeavesAllViewsUnchanged_AndGenuineRetryStillApplies()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(1, (await committer.CommitAsync(Commit(0, "fault-seed"), default)).Version);
        var before = await ReadViewsAsync(committer);
        var next = Commit(1, "fault-next", attempt: 2, transactionId: "txn-next",
            batchStage: BatchStage.Verified, evidenceStage: BatchEvidenceStage.Verified);

        // The hook may throw the exception itself...
        committer.FaultBeforeApply = _ => throw new IOException("simulated_commit_interruption");
        await Assert.ThrowsAsync<IOException>(() => committer.CommitAsync(next, default));
        await AssertViewsUnchangedAsync(committer, before);

        // ...or return it, as the W0 tests did originally.
        committer.FaultBeforeApply = _ => new InvalidOperationException("simulated_returned_fault");
        var returned = await Assert.ThrowsAsync<InvalidOperationException>(() => committer.CommitAsync(next, default));
        Assert.Equal("simulated_returned_fault", returned.Message);
        await AssertViewsUnchangedAsync(committer, before);

        // No idempotency record was left behind: the genuine retry is Applied, not Duplicate/Conflict.
        committer.FaultBeforeApply = null;
        var applied = await committer.CommitAsync(next, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(2, applied.Version);
        var state = await committer.ReadStateAsync(Stream(), default);
        Assert.Equal(2, state!.Version);
        Assert.Equal(BatchStage.Verified, state.Batch.Stage);
        Assert.Equal(BatchEvidenceStage.Verified, state.Evidence.Stage);
        Assert.Equal(2, (await committer.QueryAsync(Query(), default)).Count);
        Assert.Equal(2, committer.Snapshot().Count);
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(), default));
    }

    [Fact]
    public async Task VerbatimReplayAfterStreamAdvanced_IsDuplicateWithOriginalVersion_AndAppendsNothing()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var first = Commit(0, "duplicate-first");
        var second = Commit(1, "duplicate-second", attempt: 2, transactionId: "txn-2");
        Assert.Equal(1, (await committer.CommitAsync(first, default)).Version);
        Assert.Equal(2, (await committer.CommitAsync(second, default)).Version);
        var before = await ReadViewsAsync(committer);

        // Idempotency is checked BEFORE ExpectedVersion: the original ExpectedVersion=0 is accepted
        // as a verbatim replay even though the current stream version is 2.
        committer.FaultBeforeApply = _ => throw new InvalidOperationException("fault_hook_must_not_run_on_duplicate");
        var replay = await committer.CommitAsync(first, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replay.Outcome);
        Assert.Equal(1, replay.Version);
        Assert.Null(replay.ConflictCode);
        await AssertViewsUnchangedAsync(committer, before);

        var replaySecond = await committer.CommitAsync(second, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replaySecond.Outcome);
        Assert.Equal(2, replaySecond.Version);
        await AssertViewsUnchangedAsync(committer, before);

        // The stream is not stuck: a new logical commit still advances it.
        committer.FaultBeforeApply = null;
        var third = Commit(2, "duplicate-third", attempt: 3, transactionId: "txn-3");
        var applied = await committer.CommitAsync(third, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(3, applied.Version);
        Assert.Equal(3, committer.Snapshot().Count);
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("expected-version")]
    [InlineData("remote-state")]
    [InlineData("expected-target-and-evidence-instance")]
    [InlineData("batch-and-evidence-stage")]
    public async Task SameKeyDifferentContent_IsIdempotencyConflict_AndLeavesAllViewsUnchanged(string change)
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var first = Commit(0, "idempotency-first");
        Assert.Equal(1, (await committer.CommitAsync(first, default)).Version);
        var before = await ReadViewsAsync(committer);

        var changed = change switch
        {
            "attempt" => first with { Evidence = first.Evidence with { Attempt = 2 } },
            "expected-version" => first with { ExpectedVersion = 1 },
            "remote-state" => first with { Evidence = first.Evidence with { RemoteState = "ABORTED" } },
            "expected-target-and-evidence-instance" => first with
            {
                ExpectedTarget = first.ExpectedTarget with { TargetInstance = "doris-b" },
                Evidence = first.Evidence with { TargetInstance = "doris-b" }
            },
            "batch-and-evidence-stage" => first with
            {
                Batch = first.Batch with { Stage = BatchStage.Verified },
                Evidence = first.Evidence with { Stage = BatchEvidenceStage.Verified }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(changed));

        committer.FaultBeforeApply = _ => throw new InvalidOperationException("fault_hook_must_not_run_on_idempotency_conflict");
        var result = await committer.CommitAsync(changed, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, result.ConflictCode);
        Assert.Equal(1, result.Version);
        await AssertViewsUnchangedAsync(committer, before);

        // The original key still maps to the original content and the stream can still advance.
        committer.FaultBeforeApply = null;
        var next = await committer.CommitAsync(
            Commit(1, "idempotency-next-" + change, attempt: 2), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, next.Outcome);
        Assert.Equal(2, next.Version);
    }

    [Fact]
    public async Task AllOperations_HonourCancellation_WithoutReadingOrMutating()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var token = cancelled.Token;

        await AssertAllCancelledAsync(committer, Commit(0, "cancelled"), Evidence(), token);
        Assert.Empty(committer.Snapshot());
        Assert.Null(await committer.ReadStateAsync(Stream(), default));

        Assert.Equal(1, (await committer.CommitAsync(Commit(0, "cancel-seed"), default)).Version);
        var before = await ReadViewsAsync(committer);

        await AssertAllCancelledAsync(committer, Commit(1, "cancelled-after-seed"), Evidence(attempt: 2), token);
        await AssertViewsUnchangedAsync(committer, before);
    }

    [Fact]
    public async Task ConcurrentCommitAppendAndReads_KeepOneWinnerPerRound_MonotonicVersion_AndConsistentViews()
    {
        const int rounds = 8;
        const int contenders = 8;
        const int legacyPerRound = 3;

        var committer = new InMemoryBatchEvidenceCommitter();
        using var stopReaders = new CancellationTokenSource();
        var readerErrors = new ConcurrentQueue<Exception>();
        var readerTasks = Enumerable.Range(0, 2).Select(readerId => Task.Run(async () =>
        {
            long lastVersion = 0;
            try
            {
                while (!stopReaders.IsCancellationRequested)
                {
                    var state = await committer.ReadStateAsync(Stream(), default);
                    var version = state?.Version ?? 0;
                    if (version < lastVersion)
                    {
                        throw new InvalidOperationException(
                            $"reader {readerId} observed version regression {lastVersion} -> {version}");
                    }
                    lastVersion = version;

                    var versioned = await committer.QueryAsync(Query(), default);
                    if (versioned.Count < version)
                    {
                        throw new InvalidOperationException(
                            $"reader {readerId} saw {versioned.Count} versioned rows for version {version}");
                    }

                    var legacy = await committer.QueryUnversionedLegacyAsync(Query(), default);
                    if (legacy.Any(e => e.RemoteState != "LEGACY"))
                    {
                        throw new InvalidOperationException(
                            $"reader {readerId} saw a non-legacy row through QueryUnversionedLegacyAsync");
                    }

                    await Task.Yield();
                }
            }
            catch (Exception ex)
            {
                readerErrors.Enqueue(ex);
            }
        })).ToArray();

        try
        {
            for (var round = 0; round < rounds; round++)
            {
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var commitTasks = Enumerable.Range(0, contenders).Select(i => Task.Run(async () =>
                {
                    await gate.Task;
                    return await committer.CommitAsync(
                        Commit(round, $"race-{round}-{i}", attempt: round * contenders + i + 1,
                            transactionId: $"race-txn-{round}-{i}"), default);
                })).ToArray();
                var appendTasks = Enumerable.Range(0, legacyPerRound).Select(i => Task.Run(async () =>
                {
                    await gate.Task;
                    await committer.AppendAsync(Evidence(
                        attempt: 1000 + round * legacyPerRound + i,
                        transactionId: $"legacy-txn-{round}-{i}", remoteState: "LEGACY"), default);
                })).ToArray();

                gate.SetResult(true);
                var results = await Task.WhenAll(commitTasks);
                await Task.WhenAll(appendTasks);

                var winner = Assert.Single(results, r => r.Outcome == BatchEvidenceCommitOutcome.Applied);
                Assert.Equal(round + 1, winner.Version);
                var losers = results.Where(r => r.Outcome != BatchEvidenceCommitOutcome.Applied).ToArray();
                Assert.Equal(contenders - 1, losers.Length);
                Assert.All(losers, loser =>
                {
                    Assert.Equal(BatchEvidenceCommitOutcome.Conflict, loser.Outcome);
                    Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, loser.ConflictCode);
                    Assert.Equal(round + 1, loser.Version);
                });

                Assert.Equal(round + 1, (await committer.ReadStateAsync(Stream(), default))!.Version);
            }
        }
        finally
        {
            stopReaders.Cancel();
            await Task.WhenAll(readerTasks);
        }

        Assert.Empty(readerErrors);
        Assert.Equal(rounds, (await committer.ReadStateAsync(Stream(), default))!.Version);
        Assert.Equal(rounds, (await committer.QueryAsync(Query(), default)).Count);
        var finalLegacy = await committer.QueryUnversionedLegacyAsync(Query(), default);
        Assert.Equal(rounds * legacyPerRound, finalLegacy.Count);
        Assert.All(finalLegacy, e => Assert.Equal("LEGACY", e.RemoteState));
        Assert.Equal(rounds + rounds * legacyPerRound, committer.Snapshot().Count);
    }

    [Fact]
    public async Task RealSamplePluginNative_FromConfig_IsAcceptedAsVersionOne()
    {
        var plugin = LoadPluginFixture();
        AssertPluginNative(plugin);

        var committer = new InMemoryBatchEvidenceCommitter();
        var before = await ReadViewsAsync(committer, plugin.Identity);
        var commit = CommitFor(plugin, 0, "plugin-native-first");

        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(commit));
        var applied = await AssertCommitAdvancesAsync(committer, before, plugin, commit);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(1, applied.Version);
        Assert.Null(applied.ConflictCode);
        var state = await committer.ReadStateAsync(Stream(plugin.Identity), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(string.Empty, state.Evidence.TargetDatabase);
        Assert.Equal([commit.Evidence], await committer.QueryAsync(QueryFor(plugin.Identity), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(QueryFor(plugin.Identity), default));
    }

    [Theory]
    [InlineData(BaselineEmpty, "expected-target-key")]
    [InlineData(BaselineVersioned, "expected-target-key")]
    [InlineData(BaselineLegacyOnly, "expected-target-key")]
    [InlineData(BaselineEmpty, "expected-target-table")]
    [InlineData(BaselineVersioned, "expected-target-table")]
    [InlineData(BaselineLegacyOnly, "expected-target-table")]
    [InlineData(BaselineEmpty, "expected-target-from-table-one")]
    [InlineData(BaselineVersioned, "expected-target-from-table-one")]
    [InlineData(BaselineLegacyOnly, "expected-target-from-table-one")]
    [InlineData(BaselineEmpty, "table-zero-identity-table-one-evidence")]
    [InlineData(BaselineVersioned, "table-zero-identity-table-one-evidence")]
    [InlineData(BaselineLegacyOnly, "table-zero-identity-table-one-evidence")]
    public async Task CrossPipelineTargetMismatch_IsRejected_WithoutPollutingAnyView_AndReleasesSameKey(
        string baseline, string mismatch)
    {
        var first = LoadDorisFixture(0);
        var second = LoadDorisFixture(1);
        Assert.NotEqual(first.Target.TargetKey, second.Target.TargetKey);
        Assert.NotEqual(first.Target.TargetTable, second.Target.TargetTable);
        Assert.Throws<ArgumentException>(() =>
            BatchEvidenceTarget.FromConfig(first.Identity, first.Config!, second.Table!));

        var committer = new InMemoryBatchEvidenceCommitter();
        await SeedBaselineStateAsync(committer, baseline, first);
        var before = await ReadViewsAsync(committer, first.Identity);
        var currentVersion = before.State?.Version ?? 0;
        var idempotencyKey = $"rejected-cross-pipeline-{baseline}-{mismatch}";
        var attempted = CommitFor(first, currentVersion, idempotencyKey, attempt: 2,
            transactionId: "txn-rejected");
        var invalid = mismatch switch
        {
            "expected-target-key" => attempted with
            {
                ExpectedTarget = first.Target with { TargetKey = second.Target.TargetKey }
            },
            "expected-target-table" => attempted with
            {
                ExpectedTarget = first.Target with { TargetTable = second.Target.TargetTable }
            },
            "expected-target-from-table-one" => attempted with
            {
                ExpectedTarget = second.Target
            },
            "table-zero-identity-table-one-evidence" => new BatchEvidenceCommit
            {
                Identity = first.Identity,
                Batch = attempted.Batch,
                Evidence = EvidenceFor(second, attempt: 2, transactionId: "txn-rejected"),
                ExpectedTarget = second.Target,
                ExpectedVersion = currentVersion,
                IdempotencyKey = idempotencyKey
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch), mismatch, "unknown mismatch")
        };

        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(invalid));
        committer.FaultBeforeApply = _ =>
            throw new InvalidOperationException("fault_hook_must_not_run_on_cross_pipeline_invalid_commit");
        var result = await committer.CommitAsync(invalid, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
        Assert.Equal(currentVersion, result.Version);
        await AssertViewsUnchangedAsync(committer, first.Identity, before);
        await AssertSeededIdempotencyStillPreservedAsync(committer, baseline, first, before);

        committer.FaultBeforeApply = null;
        var valid = CommitFor(first, currentVersion, invalid.IdempotencyKey, attempt: 2,
            transactionId: "txn-valid-after-cross-pipeline-rejection");
        await AssertCommitAdvancesAsync(committer, before, first, valid);
    }

    [Theory]
    [InlineData(BaselineEmpty, "evidence-fake-database")]
    [InlineData(BaselineVersioned, "evidence-fake-database")]
    [InlineData(BaselineLegacyOnly, "evidence-fake-database")]
    [InlineData(BaselineEmpty, "evidence-blank-database")]
    [InlineData(BaselineVersioned, "evidence-blank-database")]
    [InlineData(BaselineLegacyOnly, "evidence-blank-database")]
    [InlineData(BaselineEmpty, "expected-fake-database")]
    [InlineData(BaselineVersioned, "expected-fake-database")]
    [InlineData(BaselineLegacyOnly, "expected-fake-database")]
    [InlineData(BaselineEmpty, "empty-scope")]
    [InlineData(BaselineVersioned, "empty-scope")]
    [InlineData(BaselineLegacyOnly, "empty-scope")]
    [InlineData(BaselineEmpty, "whitespace-scope")]
    [InlineData(BaselineVersioned, "whitespace-scope")]
    [InlineData(BaselineLegacyOnly, "whitespace-scope")]
    [InlineData(BaselineEmpty, "null-scope")]
    [InlineData(BaselineVersioned, "null-scope")]
    [InlineData(BaselineLegacyOnly, "null-scope")]
    [InlineData(BaselineEmpty, "unknown-scope-kind")]
    [InlineData(BaselineVersioned, "unknown-scope-kind")]
    [InlineData(BaselineLegacyOnly, "unknown-scope-kind")]
    public async Task PluginNative_ForgedOrMissingNativeTarget_IsRejected_WithoutPollutingAnyView_AndReleasesSameKey(
        string baseline, string mutation)
    {
        var plugin = LoadPluginFixture();
        AssertPluginNative(plugin);
        var committer = new InMemoryBatchEvidenceCommitter();
        await SeedBaselineStateAsync(committer, baseline, plugin);
        var before = await ReadViewsAsync(committer, plugin.Identity);
        var currentVersion = before.State?.Version ?? 0;
        var idempotencyKey = $"rejected-plugin-native-{baseline}-{mutation}";
        var attempted = CommitFor(plugin, currentVersion, idempotencyKey, attempt: 2,
            transactionId: "txn-rejected");
        var invalid = mutation switch
        {
            "evidence-fake-database" => attempted with
            {
                Evidence = attempted.Evidence with { TargetDatabase = "fake_db" }
            },
            "evidence-blank-database" => attempted with
            {
                Evidence = attempted.Evidence with { TargetDatabase = " " }
            },
            "expected-fake-database" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with { TargetDatabase = "fake_db" }
            },
            "empty-scope" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with { TargetScope = "" }
            },
            "whitespace-scope" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with { TargetScope = "   " }
            },
            "null-scope" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with { TargetScope = null }
            },
            "unknown-scope-kind" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with
                {
                    TargetScopeKind = (BatchEvidenceTargetScopeKind)99
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "unknown mutation")
        };

        var expectedConflictCode = mutation switch
        {
            "evidence-fake-database" or "evidence-blank-database" => BatchEvidenceCommitCodes.IdentityMismatch,
            _ => BatchEvidenceCommitCodes.Invalid
        };
        Assert.Equal(expectedConflictCode, BatchEvidenceCommitRules.ValidateCommit(invalid));
        committer.FaultBeforeApply = _ =>
            throw new InvalidOperationException("fault_hook_must_not_run_on_invalid_plugin_commit");
        var result = await committer.CommitAsync(invalid, default);

        AssertValidationConflict(result);
        Assert.Equal(expectedConflictCode, result.ConflictCode);
        Assert.Equal(currentVersion, result.Version);
        await AssertViewsUnchangedAsync(committer, plugin.Identity, before);
        await AssertSeededIdempotencyStillPreservedAsync(committer, baseline, plugin, before);

        committer.FaultBeforeApply = null;
        var valid = CommitFor(plugin, currentVersion, invalid.IdempotencyKey, attempt: 2,
            transactionId: "txn-valid-after-plugin-rejection");
        await AssertCommitAdvancesAsync(committer, before, plugin, valid);
    }

    [Theory]
    [InlineData(BaselineEmpty, "empty-database")]
    [InlineData(BaselineVersioned, "empty-database")]
    [InlineData(BaselineLegacyOnly, "empty-database")]
    [InlineData(BaselineEmpty, "nonempty-scope")]
    [InlineData(BaselineVersioned, "nonempty-scope")]
    [InlineData(BaselineLegacyOnly, "nonempty-scope")]
    [InlineData(BaselineEmpty, "empty-database-with-native-scope")]
    [InlineData(BaselineVersioned, "empty-database-with-native-scope")]
    [InlineData(BaselineLegacyOnly, "empty-database-with-native-scope")]
    public async Task DorisDatabaseTarget_CannotBorrowNativeScope_AndRemainsUnpolluted_AfterRejectingSameKey(
        string baseline, string mutation)
    {
        var doris = LoadDorisFixture(0);
        var plugin = LoadPluginFixture();
        Assert.Equal(BatchEvidenceTargetScopeKind.Database, doris.Target.TargetScopeKind);
        Assert.Null(doris.Target.TargetScope);
        Assert.False(string.IsNullOrWhiteSpace(doris.Target.TargetDatabase));
        AssertPluginNative(plugin);

        var committer = new InMemoryBatchEvidenceCommitter();
        await SeedBaselineStateAsync(committer, baseline, doris);
        var before = await ReadViewsAsync(committer, doris.Identity);
        var currentVersion = before.State?.Version ?? 0;
        var idempotencyKey = $"rejected-doris-native-borrow-{baseline}-{mutation}";
        var attempted = CommitFor(doris, currentVersion, idempotencyKey, attempt: 2,
            transactionId: "txn-rejected");
        var invalid = mutation switch
        {
            "empty-database" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with { TargetDatabase = "" },
                Evidence = attempted.Evidence with { TargetDatabase = "" }
            },
            "nonempty-scope" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with { TargetScope = "borrowed-native-scope" }
            },
            "empty-database-with-native-scope" => attempted with
            {
                ExpectedTarget = attempted.ExpectedTarget with
                {
                    TargetDatabase = "",
                    TargetScope = plugin.Target.TargetScope
                },
                Evidence = attempted.Evidence with { TargetDatabase = "" }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "unknown mutation")
        };

        Assert.Equal(BatchEvidenceCommitCodes.Invalid, BatchEvidenceCommitRules.ValidateCommit(invalid));
        committer.FaultBeforeApply = _ =>
            throw new InvalidOperationException("fault_hook_must_not_run_on_invalid_doris_commit");
        var result = await committer.CommitAsync(invalid, default);

        AssertValidationConflict(result);
        Assert.Equal(BatchEvidenceCommitCodes.Invalid, result.ConflictCode);
        Assert.Equal(currentVersion, result.Version);
        await AssertViewsUnchangedAsync(committer, doris.Identity, before);
        await AssertSeededIdempotencyStillPreservedAsync(committer, baseline, doris, before);

        committer.FaultBeforeApply = null;
        var valid = CommitFor(doris, currentVersion, invalid.IdempotencyKey, attempt: 2,
            transactionId: "txn-valid-after-doris-rejection");
        await AssertCommitAdvancesAsync(committer, before, doris, valid);
    }

    [Fact]
    public async Task PluginNative_DifferentDirectories_AreIsolatedStreams_WithIndependentVersionsLegacyAndIdempotency()
    {
        var output = LoadPluginFixture("./output");
        var outputOther = LoadPluginFixture("./output-other");
        AssertPluginNative(output);
        AssertPluginNative(outputOther);
        Assert.NotEqual(output.Target.TargetScope, outputOther.Target.TargetScope);
        Assert.NotEqual(output.Identity.MappingHash, outputOther.Identity.MappingHash);
        Assert.Equal(output.Identity.ProjectName, outputOther.Identity.ProjectName);
        Assert.Equal(output.Identity.PipelineId, outputOther.Identity.PipelineId);
        Assert.NotEqual(
            BatchEvidenceStream.For(output.Identity, Label),
            BatchEvidenceStream.For(outputOther.Identity, Label));

        var committer = new InMemoryBatchEvidenceCommitter();
        var firstOutput = CommitFor(output, 0, "shared-native-idempotency-key", attempt: 1,
            transactionId: "txn-output-1");
        var firstOther = CommitFor(outputOther, 0, "shared-native-idempotency-key", attempt: 1,
            transactionId: "txn-other-1");
        var appliedOutput = await committer.CommitAsync(firstOutput, default);
        var appliedOther = await committer.CommitAsync(firstOther, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedOutput.Outcome);
        Assert.Equal(1, appliedOutput.Version);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedOther.Outcome);
        Assert.Equal(1, appliedOther.Version);

        var secondOutput = CommitFor(output, 1, "output-second", attempt: 2, transactionId: "txn-output-2");
        Assert.Equal(2, (await committer.CommitAsync(secondOutput, default)).Version);
        var outputLegacy = EvidenceFor(output, attempt: 100, transactionId: "txn-legacy-output",
            remoteState: "ABORTED");
        await committer.AppendAsync(outputLegacy, default);

        var stateOutput = await committer.ReadStateAsync(Stream(output.Identity), default);
        var stateOther = await committer.ReadStateAsync(Stream(outputOther.Identity), default);
        Assert.NotNull(stateOutput);
        Assert.NotNull(stateOther);
        Assert.Equal(2, stateOutput!.Version);
        Assert.Equal(1, stateOther!.Version);
        Assert.Equal(secondOutput.Evidence, stateOutput.Evidence);
        Assert.Equal(firstOther.Evidence, stateOther.Evidence);
        Assert.Equal([firstOutput.Evidence, secondOutput.Evidence],
            await committer.QueryAsync(QueryFor(output.Identity), default));
        Assert.Equal([firstOther.Evidence], await committer.QueryAsync(QueryFor(outputOther.Identity), default));
        Assert.Equal([outputLegacy],
            await committer.QueryUnversionedLegacyAsync(QueryFor(output.Identity), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(QueryFor(outputOther.Identity), default));

        var replayOther = await committer.CommitAsync(firstOther, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replayOther.Outcome);
        Assert.Equal(1, replayOther.Version);
        Assert.Equal([firstOther.Evidence], await committer.QueryAsync(QueryFor(outputOther.Identity), default));

        // History is the shared, append-only audit view by contract; recovery input and version state are per stream.
        BatchEvidence[] sharedHistory =
        [
            firstOutput.Evidence,
            firstOther.Evidence,
            secondOutput.Evidence,
            outputLegacy
        ];
        Assert.Equal(sharedHistory, committer.Snapshot());
        Assert.Equal(sharedHistory, await committer.ListByLabelAsync(
            output.Identity.ProjectName, output.Identity.PipelineId, Label, default));
        Assert.Equal(sharedHistory, await committer.ListByPipelineAsync(
            output.Identity.ProjectName, output.Identity.PipelineId, default));
    }

    [Theory]
    [InlineData(BaselineEmpty, "null-commit")]
    [InlineData(BaselineVersioned, "null-commit")]
    [InlineData(BaselineLegacyOnly, "null-commit")]
    [InlineData(BaselineEmpty, "null-identity")]
    [InlineData(BaselineVersioned, "null-identity")]
    [InlineData(BaselineLegacyOnly, "null-identity")]
    [InlineData(BaselineEmpty, "null-evidence")]
    [InlineData(BaselineVersioned, "null-evidence")]
    [InlineData(BaselineLegacyOnly, "null-evidence")]
    [InlineData(BaselineEmpty, "null-target")]
    [InlineData(BaselineVersioned, "null-target")]
    [InlineData(BaselineLegacyOnly, "null-target")]
    [InlineData(BaselineEmpty, "format-unsupported")]
    [InlineData(BaselineVersioned, "format-unsupported")]
    [InlineData(BaselineLegacyOnly, "format-unsupported")]
    [InlineData(BaselineEmpty, "negative-expected-version")]
    [InlineData(BaselineVersioned, "negative-expected-version")]
    [InlineData(BaselineLegacyOnly, "negative-expected-version")]
    [InlineData(BaselineEmpty, "blank-idempotency-key")]
    [InlineData(BaselineVersioned, "blank-idempotency-key")]
    [InlineData(BaselineLegacyOnly, "blank-idempotency-key")]
    [InlineData(BaselineEmpty, "blank-evidence-label")]
    [InlineData(BaselineVersioned, "blank-evidence-label")]
    [InlineData(BaselineLegacyOnly, "blank-evidence-label")]
    [InlineData(BaselineEmpty, "foreign-evidence-label")]
    [InlineData(BaselineVersioned, "foreign-evidence-label")]
    [InlineData(BaselineLegacyOnly, "foreign-evidence-label")]
    public async Task MalformedCommit_AcrossBaselineStates_IsRejectedWithSafeKnownVersion_AndDoesNotMutateAnyView(
        string baseline, string malformed)
    {
        var fixture = LoadDorisFixture(0);
        var committer = new InMemoryBatchEvidenceCommitter();
        await SeedBaselineStateAsync(committer, baseline, fixture);
        var before = await ReadViewsAsync(committer, fixture.Identity);
        var currentVersion = before.State?.Version ?? 0;
        var idempotencyKey = $"malformed-{baseline}-{malformed}";
        var attempted = CommitFor(fixture, currentVersion, idempotencyKey, attempt: 2,
            transactionId: "txn-malformed");
        BatchEvidenceCommit? invalid = malformed switch
        {
            "null-commit" => null,
            "null-identity" => attempted with { Identity = null! },
            "null-evidence" => attempted with { Evidence = null! },
            "null-target" => attempted with { ExpectedTarget = null! },
            "format-unsupported" => attempted with { FormatVersion = 2 },
            "negative-expected-version" => attempted with { ExpectedVersion = -1 },
            "blank-idempotency-key" => attempted with { IdempotencyKey = " " },
            "blank-evidence-label" => attempted with
            {
                Evidence = attempted.Evidence with { Label = " " }
            },
            "foreign-evidence-label" => attempted with
            {
                Evidence = attempted.Evidence with { Label = "foreign-label" }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(malformed), malformed, "unknown malformed commit")
        };

        var expectedConflictCode = malformed switch
        {
            "format-unsupported" => BatchEvidenceCommitCodes.FormatUnsupported,
            "foreign-evidence-label" => BatchEvidenceCommitCodes.IdentityMismatch,
            _ => BatchEvidenceCommitCodes.Invalid
        };
        Assert.Equal(expectedConflictCode, BatchEvidenceCommitRules.ValidateCommit(invalid));
        committer.FaultBeforeApply = _ =>
            throw new InvalidOperationException("fault_hook_must_not_run_on_malformed_commit");
        var result = await committer.CommitAsync(invalid!, default);

        AssertValidationConflict(result);
        Assert.Equal(expectedConflictCode, result.ConflictCode);
        var expectedReportedVersion = malformed is
            "null-commit" or "null-identity" or "null-evidence" or "blank-evidence-label" or "foreign-evidence-label"
                ? 0L
                : currentVersion;
        Assert.Equal(expectedReportedVersion, result.Version);
        await AssertViewsUnchangedAsync(committer, fixture.Identity, before);
        await AssertSeededIdempotencyStillPreservedAsync(committer, baseline, fixture, before);

        committer.FaultBeforeApply = null;
        var invalidKey = invalid?.IdempotencyKey;
        var validKey = string.IsNullOrWhiteSpace(invalidKey)
            ? $"valid-after-malformed-{baseline}-{malformed}"
            : invalidKey!;
        var valid = CommitFor(fixture, currentVersion, validKey, attempt: 2,
            transactionId: "txn-valid-after-malformed");
        await AssertCommitAdvancesAsync(committer, before, fixture, valid);
    }

    [Theory]
    [InlineData(BaselineEmpty, 1L)]
    [InlineData(BaselineVersioned, 0L)]
    [InlineData(BaselineVersioned, 2L)]
    [InlineData(BaselineLegacyOnly, 1L)]
    public async Task WrongExpectedVersion_AcrossBaselineStates_LeavesAllViewsUnchanged_AndReleasesSameKey(
        string baseline, long wrongExpectedVersion)
    {
        var fixture = LoadDorisFixture(0);
        var committer = new InMemoryBatchEvidenceCommitter();
        await SeedBaselineStateAsync(committer, baseline, fixture);
        var before = await ReadViewsAsync(committer, fixture.Identity);
        var currentVersion = before.State?.Version ?? 0;
        Assert.NotEqual(currentVersion, wrongExpectedVersion);
        var candidate = CommitFor(fixture, wrongExpectedVersion,
            $"version-matrix-{baseline}-{wrongExpectedVersion}", attempt: 2, transactionId: "txn-wrong-version");
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(candidate));

        committer.FaultBeforeApply = _ =>
            throw new InvalidOperationException("fault_hook_must_not_run_on_version_conflict");
        var result = await committer.CommitAsync(candidate, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, result.ConflictCode);
        Assert.Equal(currentVersion, result.Version);
        await AssertViewsUnchangedAsync(committer, fixture.Identity, before);
        await AssertSeededIdempotencyStillPreservedAsync(committer, baseline, fixture, before);

        committer.FaultBeforeApply = null;
        var valid = CommitFor(fixture, currentVersion, candidate.IdempotencyKey, attempt: 2,
            transactionId: "txn-valid-after-version-conflict");
        await AssertCommitAdvancesAsync(committer, before, fixture, valid);
    }

    [Theory]
    [InlineData(BaselineEmpty)]
    [InlineData(BaselineVersioned)]
    [InlineData(BaselineLegacyOnly)]
    public async Task FaultBeforeApply_AcrossBaselineStates_LeavesAllViewsUnchanged_AndGenuineRetryStillApplies(
        string baseline)
    {
        var fixture = LoadDorisFixture(0);
        var committer = new InMemoryBatchEvidenceCommitter();
        await SeedBaselineStateAsync(committer, baseline, fixture);
        var before = await ReadViewsAsync(committer, fixture.Identity);
        var currentVersion = before.State?.Version ?? 0;
        var next = CommitFor(fixture, currentVersion, $"fault-matrix-{baseline}", attempt: 2,
            transactionId: "txn-fault-matrix");

        committer.FaultBeforeApply = _ => throw new IOException("simulated_fault_across_baseline_states");
        await Assert.ThrowsAsync<IOException>(() => committer.CommitAsync(next, default));
        await AssertViewsUnchangedAsync(committer, fixture.Identity, before);
        await AssertSeededIdempotencyStillPreservedAsync(committer, baseline, fixture, before);

        committer.FaultBeforeApply = null;
        await AssertCommitAdvancesAsync(committer, before, fixture, next);
    }

    [Fact]
    public async Task AllOperations_AfterLegacyAppend_HonourCancellation_WithoutMutatingAnyView()
    {
        var fixture = new PipelineFixture(s_identity, TargetFor(s_identity));
        var committer = new InMemoryBatchEvidenceCommitter();
        await committer.AppendAsync(
            Evidence(attempt: 100, transactionId: "legacy-cancel", remoteState: "ABORTED"), default);
        var before = await ReadViewsAsync(committer);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledCommit = Commit(0, "cancelled-after-legacy", attempt: 2, transactionId: "txn-cancelled");
        await AssertAllCancelledAsync(
            committer, cancelledCommit, Evidence(attempt: 2, transactionId: "cancelled-append"), cancelled.Token);

        await AssertViewsUnchangedAsync(committer, before);
        Assert.Null(await committer.ReadStateAsync(Stream(), default));
        await AssertCommitAdvancesAsync(committer, before, fixture, cancelledCommit);
    }

    [Fact]
    public async Task IdempotencyConflict_WithLegacyPresent_LeavesAllViewsUnchanged_AndNextCommitAdvances()
    {
        var fixture = new PipelineFixture(s_identity, TargetFor(s_identity));
        var committer = new InMemoryBatchEvidenceCommitter();
        await committer.AppendAsync(
            Evidence(attempt: 100, transactionId: "legacy-idempotency", remoteState: "ABORTED"), default);
        var first = Commit(0, "legacy-idempotency-first", attempt: 2, transactionId: "txn-first-after-legacy");
        Assert.Equal(1, (await committer.CommitAsync(first, default)).Version);
        var before = await ReadViewsAsync(committer);
        var changed = first with { Evidence = first.Evidence with { RemoteState = "ABORTED" } };
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(changed));

        committer.FaultBeforeApply = _ =>
            throw new InvalidOperationException("fault_hook_must_not_run_on_legacy_idempotency_conflict");
        var result = await committer.CommitAsync(changed, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, result.ConflictCode);
        Assert.Equal(1, result.Version);
        await AssertViewsUnchangedAsync(committer, before);

        var replay = await committer.CommitAsync(first, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replay.Outcome);
        Assert.Equal(1, replay.Version);
        await AssertViewsUnchangedAsync(committer, before);

        committer.FaultBeforeApply = null;
        var next = Commit(1, "legacy-idempotency-next", attempt: 3, transactionId: "txn-next-after-legacy");
        await AssertCommitAdvancesAsync(committer, before, fixture, next);
    }

    private static async Task AssertAllCancelledAsync(
        InMemoryBatchEvidenceCommitter committer, BatchEvidenceCommit commit, BatchEvidence evidence,
        CancellationToken token)
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committer.CommitAsync(commit, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committer.AppendAsync(evidence, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committer.ReadStateAsync(Stream(), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committer.QueryAsync(Query(), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => committer.QueryUnversionedLegacyAsync(Query(), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => committer.ListByLabelAsync(s_identity.ProjectName, s_identity.PipelineId, Label, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => committer.ListByPipelineAsync(s_identity.ProjectName, s_identity.PipelineId, token));
    }

    private static Task<EvidenceViews> ReadViewsAsync(InMemoryBatchEvidenceCommitter committer) =>
        ReadViewsAsync(committer, s_identity);

    private static async Task<EvidenceViews> ReadViewsAsync(
        InMemoryBatchEvidenceCommitter committer, PipelineIdentity identity)
    {
        return new EvidenceViews(
            await committer.ReadStateAsync(Stream(identity), default),
            await committer.QueryAsync(QueryFor(identity), default),
            await committer.QueryUnversionedLegacyAsync(QueryFor(identity), default),
            committer.Snapshot(),
            await committer.ListByLabelAsync(identity.ProjectName, identity.PipelineId, Label, default),
            await committer.ListByPipelineAsync(identity.ProjectName, identity.PipelineId, default));
    }

    private static Task AssertViewsUnchangedAsync(
        InMemoryBatchEvidenceCommitter committer, EvidenceViews before) =>
        AssertViewsUnchangedAsync(committer, s_identity, before);

    private static async Task AssertViewsUnchangedAsync(
        InMemoryBatchEvidenceCommitter committer, PipelineIdentity identity, EvidenceViews before)
    {
        var after = await ReadViewsAsync(committer, identity);
        Assert.Equal(before.State, after.State);
        Assert.Equal(before.Versioned, after.Versioned);
        Assert.Equal(before.Legacy, after.Legacy);
        Assert.Equal(before.History, after.History);
        Assert.Equal(before.ByLabel, after.ByLabel);
        Assert.Equal(before.ByPipeline, after.ByPipeline);
    }

    private static async Task AssertSeededIdempotencyStillPreservedAsync(
        InMemoryBatchEvidenceCommitter committer, string baseline, PipelineFixture fixture, EvidenceViews before)
    {
        if (baseline != BaselineVersioned)
        {
            return;
        }

        var replay = await committer.CommitAsync(CommitFor(fixture, 0, "baseline-seed"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replay.Outcome);
        Assert.Equal(1, replay.Version);
        Assert.Null(replay.ConflictCode);
        await AssertViewsUnchangedAsync(committer, fixture.Identity, before);
    }

    private static async Task<BatchEvidenceCommitResult> AssertCommitAdvancesAsync(
        InMemoryBatchEvidenceCommitter committer, EvidenceViews before, PipelineFixture fixture,
        BatchEvidenceCommit valid)
    {
        var currentVersion = before.State?.Version ?? 0;
        Assert.Equal(currentVersion, valid.ExpectedVersion);
        Assert.Equal(fixture.Identity, valid.Identity);
        Assert.Equal(fixture.Target, valid.ExpectedTarget);
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(valid));

        var applied = await committer.CommitAsync(valid, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(currentVersion + 1, applied.Version);
        Assert.Null(applied.ConflictCode);

        var after = await ReadViewsAsync(committer, fixture.Identity);
        Assert.NotNull(after.State);
        Assert.Equal(currentVersion + 1, after.State!.Version);
        Assert.Equal(Stream(fixture.Identity), after.State.Stream);
        Assert.Equal(valid.Evidence, after.State.Evidence);
        Assert.Equal(valid.Batch, after.State.Batch);
        Assert.Equal(before.Versioned.Append(valid.Evidence), after.Versioned);
        Assert.Equal(before.Legacy, after.Legacy);
        Assert.Equal(before.History.Append(valid.Evidence), after.History);
        Assert.Equal(before.ByLabel.Append(valid.Evidence), after.ByLabel);
        Assert.Equal(before.ByPipeline.Append(valid.Evidence), after.ByPipeline);
        return applied;
    }

    private static async Task SeedBaselineStateAsync(
        InMemoryBatchEvidenceCommitter committer, string baseline, PipelineFixture fixture)
    {
        switch (baseline)
        {
            case BaselineEmpty:
                Assert.Null(await committer.ReadStateAsync(Stream(fixture.Identity), default));
                return;
            case BaselineVersioned:
            {
                var applied = await committer.CommitAsync(CommitFor(fixture, 0, "baseline-seed"), default);
                Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
                Assert.Equal(1, applied.Version);
                return;
            }
            case BaselineLegacyOnly:
            {
                var legacy = EvidenceFor(fixture, attempt: 100, transactionId: "txn-legacy-baseline",
                    remoteState: "ABORTED");
                await committer.AppendAsync(legacy, default);
                Assert.Null(await committer.ReadStateAsync(Stream(fixture.Identity), default));
                Assert.Equal([legacy],
                    await committer.QueryUnversionedLegacyAsync(QueryFor(fixture.Identity), default));
                return;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(baseline), baseline, "unknown baseline state");
        }
    }

    private static void AssertValidationConflict(BatchEvidenceCommitResult result)
    {
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.True(
            result.ConflictCode == BatchEvidenceCommitCodes.Invalid ||
            result.ConflictCode == BatchEvidenceCommitCodes.FormatUnsupported ||
            result.ConflictCode == BatchEvidenceCommitCodes.IdentityMismatch,
            $"Expected a validation conflict, got '{result.ConflictCode}'.");
    }

    private static void AssertPluginNative(PipelineFixture fixture)
    {
        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, fixture.Target.TargetScopeKind);
        Assert.Equal(string.Empty, fixture.Target.TargetDatabase);
        Assert.False(string.IsNullOrWhiteSpace(fixture.Target.TargetScope));
    }

    private static PipelineFixture LoadDorisFixture(int tableIndex)
    {
        var path = Path.Combine(FindRepoRoot(), "configs", "lethewake.sample.json");
        var config = ConfigDocument.Parse(File.ReadAllText(path), path);
        return Fixture(config, config.Tables[tableIndex]);
    }

    private static PipelineFixture LoadPluginFixture(string directory = "./output")
    {
        var path = Path.Combine(FindRepoRoot(), "samples", "plugins", "lethewake.v2.json");
        var document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var connections = document["Connections"]!.AsObject();
        var audit = connections["audit"]!.AsObject();
        audit["Options"]!.AsObject()["Directory"] = directory;
        var config = ConfigDocument.Parse(document.ToJsonString(), path);
        return Fixture(config, Assert.Single(config.Tables));
    }

    private static PipelineFixture Fixture(LetheWakeConfig config, TableSyncConfig table)
    {
        var identity = TablePlan.Create(config, table).Identity;
        var target = BatchEvidenceTarget.FromConfig(identity, config, table);
        Assert.Equal(identity.TargetKey, target.TargetKey);
        Assert.Equal(table.TargetTable, target.TargetTable);
        return new PipelineFixture(identity, target, config, table);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate LetheWake.slnx from the test output directory.");
    }

    private static BoundRecoveryDecision Bind(BatchEvidenceCommittedState state) =>
        BoundRecoveryDecision.FromState(state, new RecoveryDecision
        {
            NextAction = RecoveryNextAction.Recheck,
            ReasonCode = "r3_versioned_evidence_test",
            EvidenceVersion = state.Version
        });

    private static BatchEvidenceStream Stream() => BatchEvidenceStream.For(s_identity, Label);

    private static BatchEvidenceStream Stream(PipelineIdentity identity) => BatchEvidenceStream.For(identity, Label);

    private static BatchEvidenceQuery Query(int? attempt = null, string? digest = null) => new()
    {
        ProjectName = s_identity.ProjectName,
        PipelineId = s_identity.PipelineId,
        MappingHash = s_identity.MappingHash,
        TargetKey = s_identity.TargetKey,
        Label = Label,
        Attempt = attempt,
        Digest = digest
    };

    private static BatchEvidenceQuery QueryFor(
        PipelineIdentity identity, int? attempt = null, string? digest = null) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        Label = Label,
        Attempt = attempt,
        Digest = digest
    };

    private static BatchEvidenceTarget TargetFor(PipelineIdentity identity) => new()
    {
        TargetKey = identity.TargetKey,
        TargetInstance = TargetInstance,
        TargetDatabase = TargetDatabase,
        TargetTable = TargetTable
    };

    private static TransferBatch Batch(BatchStage stage) =>
        new(Label, "run-01", SyncMode.Full, "split-4", 4, Digest, 50000, null, null, stage)
        {
            Binding = "binding-01",
            LayoutHash = "layout-01",
            DecisionDigest = "decision-01",
            SourceRowEnd = 200000
        };

    private static BatchEvidence Evidence(
        int attempt = 1, string transactionId = "txn-1", string remoteState = "VISIBLE",
        BatchEvidenceStage stage = BatchEvidenceStage.Observed) => new()
    {
        ProjectName = s_identity.ProjectName,
        PipelineId = s_identity.PipelineId,
        MappingHash = s_identity.MappingHash,
        TargetKey = s_identity.TargetKey,
        TargetInstance = TargetInstance,
        TargetDatabase = TargetDatabase,
        TargetTable = TargetTable,
        Label = Label,
        Digest = Digest,
        Range = s_range,
        Attempt = attempt,
        Stage = stage,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_at,
        RemoteState = remoteState,
        TransactionId = transactionId,
        Rows = new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 }
    };

    private static BatchEvidence EvidenceFor(
        PipelineFixture fixture, int attempt = 1, string transactionId = "txn-1", string remoteState = "VISIBLE",
        BatchEvidenceStage stage = BatchEvidenceStage.Observed) => new()
    {
        ProjectName = fixture.Identity.ProjectName,
        PipelineId = fixture.Identity.PipelineId,
        MappingHash = fixture.Identity.MappingHash,
        TargetKey = fixture.Identity.TargetKey,
        TargetInstance = fixture.Target.TargetInstance,
        TargetDatabase = fixture.Target.TargetDatabase,
        TargetTable = fixture.Target.TargetTable,
        Label = Label,
        Digest = Digest,
        Range = s_range,
        Attempt = attempt,
        Stage = stage,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_at,
        RemoteState = remoteState,
        TransactionId = transactionId,
        Rows = new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 }
    };

    private static BatchEvidenceCommit Commit(
        long expectedVersion, string idempotencyKey, int attempt = 1, string transactionId = "txn-1",
        string remoteState = "VISIBLE", BatchStage batchStage = BatchStage.Dispatched,
        BatchEvidenceStage evidenceStage = BatchEvidenceStage.Observed) => new()
    {
        Identity = s_identity,
        Batch = Batch(batchStage),
        Evidence = Evidence(attempt, transactionId, remoteState, evidenceStage),
        ExpectedTarget = TargetFor(s_identity),
        ExpectedVersion = expectedVersion,
        IdempotencyKey = idempotencyKey
    };

    private static BatchEvidenceCommit CommitFor(
        PipelineFixture fixture, long expectedVersion, string idempotencyKey, int attempt = 1,
        string transactionId = "txn-1", string remoteState = "VISIBLE", BatchStage batchStage = BatchStage.Dispatched,
        BatchEvidenceStage evidenceStage = BatchEvidenceStage.Observed) => new()
    {
        Identity = fixture.Identity,
        Batch = Batch(batchStage),
        Evidence = EvidenceFor(fixture, attempt, transactionId, remoteState, evidenceStage),
        ExpectedTarget = fixture.Target,
        ExpectedVersion = expectedVersion,
        IdempotencyKey = idempotencyKey
    };

    private sealed record PipelineFixture(
        PipelineIdentity Identity,
        BatchEvidenceTarget Target,
        LetheWakeConfig? Config = null,
        TableSyncConfig? Table = null);

    private sealed record EvidenceViews(
        BatchEvidenceCommittedState? State,
        IReadOnlyList<BatchEvidence> Versioned,
        IReadOnlyList<BatchEvidence> Legacy,
        IReadOnlyList<BatchEvidence> History,
        IReadOnlyList<BatchEvidence> ByLabel,
        IReadOnlyList<BatchEvidence> ByPipeline);
}
