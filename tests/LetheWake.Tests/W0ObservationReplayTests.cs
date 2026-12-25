using LetheWake.Contracts;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// R3 supplement (04): replay and idempotency at the consumer boundary. Each logical observation owns a
/// stable observation id and therefore a stable idempotency key. Two distinct observations of the same
/// attempt and the same <see cref="BatchEvidenceStage"/> must both apply; replaying one observation
/// returns Duplicate with the ORIGINAL version (not the latest stream version) and writes nothing.
/// </summary>
public sealed class W0ObservationReplayTests
{
    private const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    private static readonly DateTimeOffset s_at = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private static readonly LetheWakeConfig s_config = new()
    {
        ProjectName = "proj-a",
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["mes_oracle"] = new() { Kind = SourceKind.Oracle, InstanceId = "mes-oracle-1" }
        },
        Doris = new DorisSinkConfig
        {
            ClusterId = "doris-a",
            Database = "ods_mfg",
            QueryHost = "doris-a",
            QueryPort = 9030
        }
    };

    private static readonly TableSyncConfig s_table = new()
    {
        Name = "mes_work_order",
        PipelineId = "orders-01",
        SourceName = "mes_oracle",
        SourceTable = "WORK_ORDER",
        TargetTable = "ods_mes_work_order"
    };

    // R4: BatchEvidenceTarget.FromConfig verifies the identity against the real TablePlan. The identity's
    // TargetKey is therefore the SHA-256 key derived from (s_config, s_table), not a placeholder. Only the
    // MappingHash keeps the fixed fixture value used by the observation replay tests.
    private static readonly PipelineIdentity s_identity =
        TablePlan.Create(s_config, s_table).Identity with { MappingHash = "map-hash-01" };

    [Fact]
    public async Task SameAttemptSameObservedStage_CommittedThenVisible_AreDistinctObservations()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var committed = Commit(s_identity, expectedVersion: 0, observationId: "obs-committed-1",
            attempt: 1, remoteState: "COMMITTED", rows: null);
        var visible = Commit(s_identity, expectedVersion: 1, observationId: "obs-visible-2",
            attempt: 1, remoteState: "VISIBLE",
            rows: new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 });

        Assert.Equal(1, committed.Evidence.Attempt);
        Assert.Equal(1, visible.Evidence.Attempt);
        Assert.Equal(BatchEvidenceStage.Observed, committed.Evidence.Stage);
        Assert.Equal(BatchEvidenceStage.Observed, visible.Evidence.Stage);
        Assert.NotEqual(committed.IdempotencyKey, visible.IdempotencyKey);
        Assert.Equal($"obs:{Label}:1:obs-committed-1", committed.IdempotencyKey);
        Assert.Equal($"obs:{Label}:1:obs-visible-2", visible.IdempotencyKey);

        var first = await committer.CommitAsync(committed, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);
        Assert.Null(first.ConflictCode);

        var second = await committer.CommitAsync(visible, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, second.Outcome);
        Assert.Equal(2, second.Version);
        Assert.Null(second.ConflictCode);

        var observations = await committer.QueryAsync(Query(s_identity), default);
        Assert.Equal(2, observations.Count);
        Assert.Equal([committed.Evidence, visible.Evidence], observations);
        Assert.Equal(["COMMITTED", "VISIBLE"], observations.Select(e => e.RemoteState));
        Assert.Equal(2, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Equal(2, committer.Snapshot().Count);
    }

    [Fact]
    public async Task VerbatimReplay_OfSameLogicalObservation_IsDuplicate_AndRecordedOnce()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var original = Commit(s_identity, expectedVersion: 0, observationId: "obs-replay-1", remoteState: "COMMITTED");
        var first = await committer.CommitAsync(original, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        // Same observationId, same payload and the same original ExpectedVersion: a network retry of the
        // same logical observation, not a new observation.
        var replayed = Commit(s_identity, expectedVersion: 0, observationId: "obs-replay-1", remoteState: "COMMITTED");
        Assert.Equal(original, replayed);
        Assert.Equal(original.IdempotencyKey, replayed.IdempotencyKey);

        var duplicate = await committer.CommitAsync(replayed, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, duplicate.Outcome);
        Assert.Equal(1, duplicate.Version);
        Assert.Null(duplicate.ConflictCode);

        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Equal([original.Evidence], await committer.QueryAsync(Query(s_identity), default));
        Assert.Single(committer.Snapshot());
    }

    [Fact]
    public async Task SameObservationKey_WithTamperedContent_IsIdempotencyConflict_AndChangesNothing()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var original = Commit(s_identity, expectedVersion: 0, observationId: "obs-tamper-1",
            remoteState: "COMMITTED", rows: null, transactionId: "txn-1");
        var first = await committer.CommitAsync(original, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        var stateBefore = await committer.ReadStateAsync(Stream(s_identity), default);
        var historyBefore = await committer.QueryAsync(Query(s_identity), default);
        var snapshotBefore = committer.Snapshot();

        var tampered = new[]
        {
            original with { Evidence = original.Evidence with { RemoteState = "VISIBLE" } },
            original with { Evidence = original.Evidence with { Rows = new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 } } },
            original with { Evidence = original.Evidence with { TransactionId = "txn-2" } },
            original with { Evidence = original.Evidence with { ObservedAtUtc = s_at.AddMinutes(1) } }
        };

        foreach (var changed in tampered)
        {
            Assert.Equal(original.IdempotencyKey, changed.IdempotencyKey);
            var result = await committer.CommitAsync(changed, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, result.ConflictCode);
            Assert.Equal(1, result.Version);
            Assert.Equal(stateBefore, await committer.ReadStateAsync(Stream(s_identity), default));
            Assert.Equal(historyBefore, await committer.QueryAsync(Query(s_identity), default));
            Assert.Equal(snapshotBefore, committer.Snapshot());
        }

        Assert.Single(committer.Snapshot());

        // The stream is not poisoned: a new logical observation still advances normally.
        var next = Commit(s_identity, expectedVersion: 1, observationId: "obs-tamper-2",
            remoteState: "VISIBLE", rows: new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 });
        var applied = await committer.CommitAsync(next, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(2, applied.Version);
        Assert.Equal(2, (await committer.QueryAsync(Query(s_identity), default)).Count);
    }

    [Fact]
    public async Task ReplayOfOldCommit_AfterStreamMovedOn_ReturnsOriginalVersion_ThenRereadAndContinue()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var commitV1 = Commit(s_identity, expectedVersion: 0, observationId: "obs-v1-committed",
            attempt: 1, remoteState: "COMMITTED", rows: null);
        var first = await committer.CommitAsync(commitV1, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);
        Assert.Equal(0, commitV1.ExpectedVersion);

        var state1 = await committer.ReadStateAsync(Stream(s_identity), default);
        var decisionAtV1 = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress, ReasonCode = "evidence_verified",
            EvidenceVersion = state1!.Version
        }.BindTo(state1);

        var commitV2 = Commit(s_identity, expectedVersion: 1, observationId: "obs-v2-visible",
            attempt: 1, remoteState: "VISIBLE", rows: new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 });
        var second = await committer.CommitAsync(commitV2, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, second.Outcome);
        Assert.Equal(2, second.Version);

        // The old commit is replayed verbatim, with its original ExpectedVersion (0) — not the latest 2.
        var duplicate = await committer.CommitAsync(commitV1, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, duplicate.Outcome);
        Assert.Equal(1, duplicate.Version);              // the ORIGINAL result version
        Assert.NotEqual(2, duplicate.Version);           // not the current stream version
        Assert.Equal(2, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Equal(2, (await committer.QueryAsync(Query(s_identity), default)).Count);
        Assert.Equal(2, committer.Snapshot().Count);

        // Duplicate is not permission to continue from Version 1: re-read ReadStateAsync for the latest state.
        var latest = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(latest);
        var latestVersion = latest!.Version;
        Assert.Equal(2, latestVersion);
        Assert.NotEqual(duplicate.Version, latestVersion);

        // The old binding is stale for the re-read state; bind a new decision on Version 2, as the producer must.
        Assert.False(BatchEvidenceCommitRules.IsDecisionCurrent(decisionAtV1, latest));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            decisionAtV1, Stream(s_identity), latest, RecoveryNextAction.CommitProgress));

        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress, ReasonCode = "evidence_reverified",
            EvidenceVersion = latest!.Version
        }.BindTo(latest!);
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(bound, latest));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), latest, RecoveryNextAction.CommitProgress));

        var commitV3 = Commit(s_identity, expectedVersion: latestVersion, observationId: "obs-v3-verified",
            attempt: 2, remoteState: "VISIBLE",
            rows: new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 },
            batchStage: BatchStage.Verified, evidenceStage: BatchEvidenceStage.Verified);
        var third = await committer.CommitAsync(commitV3, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, third.Outcome);
        Assert.Equal(3, third.Version);
        Assert.Equal(3, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Equal(3, (await committer.QueryAsync(Query(s_identity), default)).Count);
        Assert.Equal(3, committer.Snapshot().Count);
    }

    private static BatchEvidenceTarget Target(PipelineIdentity identity) =>
        BatchEvidenceTarget.FromConfig(identity, s_config with { ProjectName = identity.ProjectName },
            s_table with { Name = identity.TableName, PipelineId = identity.PipelineId });

    private static BatchEvidenceStream Stream(PipelineIdentity identity) => BatchEvidenceStream.For(identity, Label);

    private static BatchEvidenceQuery Query(PipelineIdentity identity) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        Label = Label
    };

    private static TransferBatch Batch(BatchStage stage = BatchStage.Dispatched) =>
        new(Label, "run-01", SyncMode.Full, "split-4", 4, Digest, 50000, null, null, stage)
        {
            Binding = "binding-01",
            LayoutHash = "layout-01",
            DecisionDigest = "decision-01",
            SourceRowEnd = 200000
        };

    private static BatchEvidence Evidence(PipelineIdentity identity, int attempt, BatchEvidenceStage stage,
        string remoteState, BatchRowCounts? rows, string transactionId)
    {
        var target = Target(identity);
        return new BatchEvidence
        {
            ProjectName = identity.ProjectName,
            PipelineId = identity.PipelineId,
            MappingHash = identity.MappingHash,
            TargetKey = identity.TargetKey,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            Label = Label,
            Digest = Digest,
            Range = new BatchRange
            {
                Split = "split-4", Ordinal = 4, ExpectedRows = 50000, SourceRowEnd = 200000
            },
            Attempt = attempt,
            Stage = stage,
            Source = BatchEvidenceSource.LoadStateQuery,
            ObservedAtUtc = s_at,
            RemoteState = remoteState,
            TransactionId = transactionId,
            Rows = rows
        };
    }

    private static BatchEvidenceCommit Commit(PipelineIdentity identity, long expectedVersion, string observationId,
        int attempt = 1, string remoteState = "COMMITTED", BatchRowCounts? rows = null, string transactionId = "txn-1",
        BatchStage batchStage = BatchStage.Dispatched,
        BatchEvidenceStage evidenceStage = BatchEvidenceStage.Observed) => new()
    {
        Identity = identity,
        Batch = Batch(batchStage),
        Evidence = Evidence(identity, attempt, evidenceStage, remoteState, rows, transactionId),
        ExpectedTarget = Target(identity),
        ExpectedVersion = expectedVersion,
        IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(Label, attempt, observationId)
    };
}
