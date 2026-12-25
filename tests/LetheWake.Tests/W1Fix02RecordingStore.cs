using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;

namespace LetheWake.Tests;

internal sealed record W1Fix02ProbeEvent(int Round, string Method, string? Label);

/// <summary>
/// Recording decorator over a real <see cref="SqliteStateStore"/>. It exposes the W1 recovery
/// capabilities unchanged (including the durable scan-progress capability) and records every
/// evidence read per test round so the bounded-scan label order and query count can be asserted.
/// </summary>
internal sealed class W1Fix02RecordingStore :
    IRecoveryStore,
    IBatchEvidenceCommitter,
    IBatchEvidenceStore,
    IRecoveryInventory,
    IRecoveryScanProgressStore
{
    private readonly SqliteStateStore _inner;

    public W1Fix02RecordingStore(SqliteStateStore inner)
    {
        _inner = inner;
    }

    public int Round { get; set; }
    public List<W1Fix02ProbeEvent> Events { get; } = [];

    /// <summary>Test hook: change the open-batch set without the store (duplicate / reordered views).</summary>
    public Func<IReadOnlyList<TransferBatch>, IReadOnlyList<TransferBatch>>? OpenBatchesTransform { get; set; }

    public void Record(string method, string? label = null) =>
        Events.Add(new W1Fix02ProbeEvent(Round, method, label));

    public W1Fix02ProbeEvent[] ForRound(int round) => Events.Where(e => e.Round == round).ToArray();

    public string[] Labels(int round, string method) => Events
        .Where(e => e.Round == round && e.Method == method && e.Label is not null)
        .Select(e => e.Label!)
        .ToArray();

    public int Count(int round, string method) => Events.Count(e => e.Round == round && e.Method == method);

    // ----- IRecoveryStore ------------------------------------------------------------------------

    public Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct) =>
        _inner.ListCheckpointsAsync(projectName, ct);

    public Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct) =>
        _inner.GetLegacyCheckpointAsync(projectName, tableName, ct);

    public Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct) =>
        _inner.GetCheckpointAsync(identity, ct);

    public Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy,
        CancellationToken ct) => _inner.InitializeCheckpointAsync(identity, checkpoint, importLegacy, ct);

    public Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct) =>
        _inner.HasIncompatibleWorkAsync(identity, ct);

    public async Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct)
    {
        var list = await _inner.GetOpenBatchesAsync(identity, ct);
        return OpenBatchesTransform is null ? list : OpenBatchesTransform(list);
    }

    public Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct) =>
        _inner.RecordBatchAsync(identity, batch, ct);

    public Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct) =>
        _inner.GetPendingAsync(identity, ct);

    public Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
        _inner.SaveOperationAsync(identity, operation, ct);

    public Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct) =>
        _inner.CommitAsync(identity, commit, ct);

    public Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct) =>
        _inner.GetColdCursorAsync(identity, ct);

    public Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct) =>
        _inner.SaveColdCursorAsync(identity, nextDay, ct);

    // ----- IBatchEvidenceCommitter ---------------------------------------------------------------

    public Task<BatchEvidenceCommitResult> CommitAsync(BatchEvidenceCommit commit, CancellationToken ct) =>
        _inner.CommitAsync(commit, ct);

    public Task<BatchEvidenceCommittedState?> ReadStateAsync(BatchEvidenceStream stream, CancellationToken ct)
    {
        Record("state", stream.Label);
        return _inner.ReadStateAsync(stream, ct);
    }

    public Task<IReadOnlyList<BatchEvidence>> QueryAsync(BatchEvidenceQuery query, CancellationToken ct)
    {
        Record("query", query.Label);
        return _inner.QueryAsync(query, ct);
    }

    public Task<IReadOnlyList<BatchEvidence>> QueryUnversionedLegacyAsync(BatchEvidenceQuery query, CancellationToken ct)
    {
        Record("legacy", query.Label);
        return _inner.QueryUnversionedLegacyAsync(query, ct);
    }

    // ----- IBatchEvidenceStore -------------------------------------------------------------------

    public Task AppendAsync(BatchEvidence evidence, CancellationToken ct) => _inner.AppendAsync(evidence, ct);

    public Task<IReadOnlyList<BatchEvidence>> ListByLabelAsync(string projectName, string pipelineId, string label,
        CancellationToken ct) => _inner.ListByLabelAsync(projectName, pipelineId, label, ct);

    public Task<IReadOnlyList<BatchEvidence>> ListByPipelineAsync(string projectName, string pipelineId,
        CancellationToken ct) => _inner.ListByPipelineAsync(projectName, pipelineId, ct);

    // ----- IRecoveryInventory --------------------------------------------------------------------

    public Task<IReadOnlyList<OpenWork>> ListOpenWorkAsync(string projectName, CancellationToken ct) =>
        _inner.ListOpenWorkAsync(projectName, ct);

    // ----- IRecoveryScanProgressStore ------------------------------------------------------------

    public Task<RecoveryScanProgress?> GetRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct)
    {
        var value = _inner.GetRecoveryScanProgressAsync(identity, ct);
        return value;
    }

    public Task SaveRecoveryScanProgressAsync(PipelineIdentity identity, RecoveryScanProgress progress,
        CancellationToken ct) => _inner.SaveRecoveryScanProgressAsync(identity, progress, ct);

    public Task DeleteRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct) =>
        _inner.DeleteRecoveryScanProgressAsync(identity, ct);
}