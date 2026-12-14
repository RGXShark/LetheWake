namespace LetheWake.Contracts;

public enum InitializationMode
{
    RequireFull,
    FromTime,
    FromNow,
    FromSequence
}

public sealed record ResourceLimits
{
    public int MaxConcurrentTables { get; init; } = 4;
    public int MaxReadersPerSource { get; init; } = 16;
    public int MaxWriters { get; init; } = 8;
    public int BufferBudgetMiB { get; init; } = 2048;
}

public sealed record PipelineIdentity(
    string ProjectName, string PipelineId, string MappingHash, string TargetKey, string TableName);

public enum BatchStage
{
    Prepared,
    Dispatched,
    Verified,
    Failed
}

public sealed record TransferBatch(
    string Label, string RunId, SyncMode Mode, string Split, int Ordinal, string Digest, long ExpectedRows,
    string? TemporaryPartition, SyncWatermark? Boundary, BatchStage Stage, StreamLoadResult? Receipt = null)
{
    public string? Binding { get; init; }
    public string? LayoutHash { get; init; }
    public string? Through { get; init; }
    public string? DecisionDigest { get; init; }
    public long? SourceRowEnd { get; init; }
    public Plugins.V1.WriteReceipt? Evidence { get; init; }
    public int FormatVersion { get; init; } = 1;
}

public enum OperationKind
{
    Acknowledge,
    Refresh,
    Script,
    Repair,
    Cleanup
}

public enum OperationState
{
    Waiting,
    Submitted,
    Manual,
    Replacing,
    Completed
}

public sealed record PendingOperation(
    string Id, OperationKind Kind, string Name, OperationState State = OperationState.Waiting,
    string? Error = null, SyncWatermark? Watermark = null, DateOnly? Day = null,
    PartitionFingerprint? Expected = null, string? DefinitionHash = null,
    DateTimeOffset? SubmittedAt = null, bool NeedsRefresh = false)
{
    public string? Binding { get; init; }
    public int FormatVersion { get; init; } = 1;
    public long? SourceRows { get; init; }
}

public sealed record RunCommit(
    SyncRunReport Report, SyncWatermark? Watermark, IReadOnlyList<PendingOperation> Operations,
    string? FinishedRepair = null, string? TemporaryPartition = null);

/// <summary>A legacy row with no verified mapping has neither a pipeline nor a mapping hash.</summary>
public sealed record CheckpointReference(string Name, string? PipelineId, string? MappingHash);

/// <summary>
/// A checkpoint and the work it creates are one local transaction. The remote
/// commit is necessarily separate and must be reconciled by its persisted label.
/// </summary>
public interface IRecoveryStore
{
    Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct);
    Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct);
    Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct);
    Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy, CancellationToken ct);
    Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct);
    Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct);
    Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct);
    Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct);
    Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct);
    Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct);
    Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct);
    Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct);
}

public interface INamedPartitionSink
{
    Task CreateNamedPartitionAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct);
}
