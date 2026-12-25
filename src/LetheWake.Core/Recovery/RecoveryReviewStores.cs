using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>An open transfer_batches row read without trusting a target derived from stored JSON.</summary>
public sealed record RecoveryReviewStoredBatch(
    string ProjectName,
    string PipelineId,
    string MappingHash,
    string TargetKey,
    string Label,
    TransferBatch Batch);

/// <summary>The read-only five-field evidence stream observed for exactly one project-scoped label.</summary>
public sealed record RecoveryReviewStreamSnapshot(
    BatchEvidenceStream Stream,
    BatchEvidenceCommittedState? State,
    IReadOnlyList<BatchEvidence> Evidence,
    IReadOnlyList<BatchEvidence> Legacy);

public sealed record RecoveryReviewStoredPending(
    string ProjectName,
    string PipelineId,
    string MappingHash,
    string TargetKey,
    PendingOperation Operation);

/// <summary>Our durable append-only recovery audit record; mapped to the shared contract by SQLite.</summary>
public sealed record RecoveryReviewAuditEntry
{
    public required string AuditId { get; init; }
    public required DateTimeOffset OccurredAtUtc { get; init; }
    public required string ProjectName { get; init; }
    public required string PipelineId { get; init; }
    public required string MappingHash { get; init; }
    public required string TargetKey { get; init; }
    public required string Action { get; init; }
    public required string Outcome { get; init; }
    public string? Label { get; init; }
    public string? OperatorId { get; init; }
    public string? ConfigVersion { get; init; }
    public string? EvidenceVersion { get; init; }
    public string? ReasonCode { get; init; }
    public string? Detail { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Optional durable capabilities used by the W3 recovery review. All reads open SQLite read-only
/// and never initialize, migrate or write; only explicit POST recheck/execute call the write methods.
/// </summary>
public interface IRecoveryReviewStore
{
    /// <summary>Open batches of exactly one project, in append order. Returns empty when no schema exists.</summary>
    Task<IReadOnlyList<RecoveryReviewStoredBatch>> ReadProjectBatchesAsync(string projectName, CancellationToken ct);

    /// <summary>Typed query over all five identity fields; versioned and legacy observations are separate.</summary>
    Task<RecoveryReviewStreamSnapshot> ReadReviewStreamAsync(BatchEvidenceStream stream, CancellationToken ct);

    /// <summary>Open pending operations of exactly one project, read without initialization or writes.</summary>
    Task<IReadOnlyList<RecoveryReviewStoredPending>> ReadProjectPendingAsync(string projectName, CancellationToken ct);
}

/// <summary>
/// Persistent append-only audit capability for the W3 review actions. List reads are project
/// scoped and read-only; append creates the audit table lazily inside the caller's explicit POST,
/// never from a GET.
/// </summary>
public interface IRecoveryReviewAuditStore
{
    Task AppendReviewAuditAsync(RecoveryReviewAuditEntry entry, CancellationToken ct);

    Task<IReadOnlyList<RecoveryReviewAuditEntry>> ListReviewAuditAsync(
        string projectName, string? pipelineId, string? label, int limit, CancellationToken ct);
}

public sealed record RecoveryReviewAcknowledgeRequest
{
    public required PipelineIdentity Identity { get; init; }
    public required string Label { get; init; }
    /// <summary>The numeric evidence stream revision re-read under the target lock and matched to the token hash.</summary>
    public required long ExpectedStateVersion { get; init; }
    /// <summary>The exact persisted local row observed during the locked recheck.</summary>
    public required TransferBatch ExpectedBatch { get; init; }
    /// <summary>The same row with only <see cref="TransferBatch.Stage"/> changed to Verified.</summary>
    public required TransferBatch NextBatch { get; init; }
    /// <summary>Written in the same SQLite transaction as the local stage reconciliation.</summary>
    public required RecoveryReviewAuditEntry Audit { get; init; }
}

public sealed record RecoveryReviewAcknowledgeResult
{
    public bool Applied { get; init; }
    public required string Code { get; init; }
    public long StateVersion { get; init; }
    public TransferBatch? Batch { get; init; }
}

/// <summary>
/// Optimistic local reconciliation: check the stream version, the exact batch row and its stage,
/// then change only the local Stage to Verified and append the audit in ONE IMMEDIATE transaction.
/// No network call, watermark, operation, evidence row or target partition is touched.
/// </summary>
public interface IRecoveryReviewApplyStore
{
    Task<RecoveryReviewAcknowledgeResult> AcknowledgeVerifiedBatchAsync(
        RecoveryReviewAcknowledgeRequest request, CancellationToken ct);
}

/// <summary>
/// Deterministic SHA-256 over the complete evidence stream plus the local batch stage/identity.
/// This is the value a recovery approval binds; it is not the numeric optimistic stream revision.
/// </summary>
public static class RecoveryReviewEvidenceVersion
{
    public static string Compute(
        RecoveryBatchAnchor anchor,
        BatchEvidenceCommittedState? state,
        IReadOnlyList<BatchEvidence> evidence,
        IReadOnlyList<BatchEvidence> legacy)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var canonical = new
        {
            formatVersion = 1,
            identity = anchor.Identity,
            target = anchor.Target,
            label = anchor.Label,
            digest = anchor.Digest,
            range = anchor.Range,
            localStage = anchor.LocalStage,
            binding = anchor.Binding,
            state = state is null ? null : new
            {
                version = state.Version,
                committedAtUtc = state.CommittedAtUtc,
                batch = state.Batch
            },
            evidence = evidence.ToArray(),
            legacy = legacy.ToArray()
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
    }
}
