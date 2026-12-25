using LetheWake.Contracts;
using LetheWake.Core.Recovery;

namespace LetheWake.Tests;

/// <summary>Synthetic, offline fixtures for 05-C2 recovery adjudication tests. No database, no network.</summary>
internal static class W1C2Fixtures
{
    public const string ProjectName = "w1c2-project";
    public const string PipelineId = "w1c2-pipeline";
    public const string TableName = "w1c2_table";
    public const string MappingHash = "mapping-hash-a";
    public const string TargetKey = "target-key-a";
    public const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    public const string Binding = "binding-a";
    public static readonly DateTimeOffset T0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    public static PipelineIdentity Identity(string? mappingHash = null, string? targetKey = null) =>
        new(ProjectName, PipelineId, mappingHash ?? MappingHash, targetKey ?? TargetKey, TableName);

    public static BatchEvidenceTarget Target(string? targetKey = null)
    {
        var key = targetKey ?? TargetKey;
        return new BatchEvidenceTarget
        {
            TargetKey = key,
            TargetInstance = "doris-a",
            TargetDatabase = "ods",
            TargetTable = "ods_w1c2_table"
        };
    }

    public static RecoveryPlanBinding Plan(PipelineIdentity? identity = null, BatchEvidenceTarget? target = null,
        string? binding = Binding)
    {
        var id = identity ?? Identity();
        return new RecoveryPlanBinding
        {
            Identity = id,
            Target = target ?? Target(id.TargetKey),
            Binding = binding
        };
    }

    public static RecoveryBatchAnchor Anchor(
        string label,
        long expectedRows = 50_000,
        int ordinal = 0,
        PipelineIdentity? identity = null,
        BatchEvidenceTarget? target = null,
        BatchStage localStage = BatchStage.Dispatched,
        string digest = Digest,
        string? binding = Binding)
    {
        var id = identity ?? Identity();
        return new RecoveryBatchAnchor
        {
            Identity = id,
            Target = target ?? Target(id.TargetKey),
            Label = label,
            Digest = digest,
            Range = new BatchRange { Split = "split-1", Ordinal = ordinal, ExpectedRows = expectedRows },
            LocalStage = localStage,
            Binding = binding
        };
    }

    public static BatchEvidence Evidence(
        RecoveryBatchAnchor anchor,
        int attempt = 1,
        BatchEvidenceStage stage = BatchEvidenceStage.Observed,
        string? remote = null,
        BatchRowCounts? rows = null,
        BatchEvidenceSource source = BatchEvidenceSource.LoadStateQuery,
        string? transactionId = null)
    {
        return new BatchEvidence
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
            Stage = stage,
            Source = source,
            ObservedAtUtc = T0,
            RemoteState = remote,
            TransactionId = transactionId,
            Rows = rows
        };
    }

    public static BatchRowCounts Counts(long loaded, long filtered = 0, long? total = null, long? unselected = null) =>
        new() { LoadedRows = loaded, FilteredRows = filtered, TotalRows = total, UnselectedRows = unselected };

    public static BatchRowCounts VerifiedCounts(long expectedRows = 50_000) =>
        new() { LoadedRows = expectedRows, FilteredRows = 0, TotalRows = expectedRows, UnselectedRows = 0 };

    public static TransferBatch Batch(RecoveryBatchAnchor anchor, BatchStage stage = BatchStage.Dispatched) =>
        new(anchor.Label, "run-w1c2", SyncMode.Full, anchor.Range.Split, anchor.Range.Ordinal, anchor.Digest,
            anchor.Range.ExpectedRows, anchor.Range.TemporaryPartition, anchor.Range.Boundary, stage)
        {
            Binding = anchor.Binding,
            Through = anchor.Range.Through,
            SourceRowEnd = anchor.Range.SourceRowEnd
        };

    public static BatchEvidenceCommit Commit(
        RecoveryBatchAnchor anchor,
        BatchEvidence evidence,
        BatchStage batchStage = BatchStage.Dispatched,
        long expectedVersion = 0,
        string observationId = "obs-1",
        BatchEvidenceTarget? expectedTarget = null)
    {
        return new BatchEvidenceCommit
        {
            Identity = anchor.Identity,
            Batch = Batch(anchor, batchStage),
            Evidence = evidence,
            ExpectedTarget = expectedTarget ?? anchor.Target,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                anchor.Label, evidence.Attempt, observationId)
        };
    }

    public static async Task<BatchEvidenceCommitResult> CommitAppliedAsync(
        InMemoryBatchEvidenceCommitter committer,
        RecoveryBatchAnchor anchor,
        BatchEvidence evidence,
        BatchStage batchStage = BatchStage.Dispatched,
        long expectedVersion = 0,
        string observationId = "obs-1")
    {
        var result = await committer.CommitAsync(Commit(anchor, evidence, batchStage, expectedVersion, observationId), default);
        if (result.Outcome != BatchEvidenceCommitOutcome.Applied)
        {
            throw new InvalidOperationException($"fixture commit not applied: {result.Outcome} {result.ConflictCode}");
        }

        return result;
    }

    public static RecoveryAdjudicationContext Context(
        int recheckBudget = 5,
        DateTimeOffset? now = null,
        RecoveryRetryPolicy? retry = null,
        RecoveryProhibition prohibitions = RecoveryProhibition.None,
        bool legacyVerified = false) => new()
    {
        NowUtc = now ?? T0,
        RecheckBudgetRemaining = recheckBudget,
        Retry = retry ?? RecoveryRetryPolicy.Default,
        Prohibitions = prohibitions,
        LegacyVerified = legacyVerified
    };

    public static async Task<RecoveryLedger> ReviewAsync(
        InMemoryBatchEvidenceCommitter committer,
        IReadOnlyList<RecoveryBatchAnchor> anchors,
        RecoveryAdjudicationContext? context = null)
    {
        var pass = await new RecoveryBatchScanner(committer).ScanAsync(anchors, null, null, default);
        return RecoveryAdjudicator.Adjudicate(pass.Cursor.Snapshots, context ?? Context());
    }

    public static async Task<RecoveryBatchReview> ReviewOneAsync(
        InMemoryBatchEvidenceCommitter committer,
        RecoveryBatchAnchor anchor,
        RecoveryAdjudicationContext? context = null) =>
        (await ReviewAsync(committer, [anchor], context)).Batches.Single();
}