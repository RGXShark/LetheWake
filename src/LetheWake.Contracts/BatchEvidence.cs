namespace LetheWake.Contracts;

/// <summary>
/// The adjudication stage of a batch-evidence observation. This is deliberately NOT the local
/// <see cref="BatchStage"/> and NOT the remote status text: the local stage stays in
/// <see cref="TransferBatch.Stage"/>, the raw remote answer stays in <see cref="BatchEvidence.RemoteState"/>,
/// and this field only records how far the observation itself has been accepted.
/// </summary>
public enum BatchEvidenceStage
{
    /// <summary>Not specified. Consumers must treat this as unusable evidence, never as Verified.</summary>
    Unspecified = 0,
    /// <summary>Raw observation persisted; no conclusive adjudication yet.</summary>
    Observed = 1,
    /// <summary>Identity, remote state and every row-count check passed.</summary>
    Verified = 2,
    /// <summary>This attempt was definitively rejected or aborted.</summary>
    Failed = 3,
    /// <summary>Evidence contradicts earlier evidence; no automatic action is allowed.</summary>
    Conflict = 4,
    /// <summary>Archived by an authorised replacement; never a success and never Verified.</summary>
    Superseded = 5
}

/// <summary>Where an observation (including its row counts) came from. Values are append-only.</summary>
public enum BatchEvidenceSource
{
    Unknown = 0,
    LocalJournal = 1,
    PutResponse = 2,
    LoadStateQuery = 3,
    TransactionQuery = 4,
    StreamLoadHistoryQuery = 5,
    PluginReceipt = 6,
    ManualAttestation = 7
}

/// <summary>
/// The source range a batch covers, mirroring the scope fields already frozen on
/// <see cref="TransferBatch"/>. <see cref="ExpectedRows"/> is part of the immutable range identity,
/// not an observed count; observed counts live in <see cref="BatchRowCounts"/> (null differs from zero).
/// </summary>
public sealed record BatchRange
{
    public required string Split { get; init; }
    public required int Ordinal { get; init; }
    public required long ExpectedRows { get; init; }
    public long? SourceRowEnd { get; init; }
    public string? Through { get; init; }
    public SyncWatermark? Boundary { get; init; }
    public string? TemporaryPartition { get; init; }
}

/// <summary>Observed row counts of one evidence record. A null member was not observed; it is not zero.</summary>
public sealed record BatchRowCounts
{
    public long? LoadedRows { get; init; }
    public long? FilteredRows { get; init; }
    public long? TotalRows { get; init; }
    public long? UnselectedRows { get; init; }
}

/// <summary>
/// One immutable observation about one labelled batch attempt. Records are appended per
/// full identity + attempt number; later observations never mutate or remove an earlier record.
/// The raw remote answer is kept verbatim in <see cref="RemoteState"/>; local progress stays in
/// <see cref="TransferBatch.Stage"/>. <see cref="FirstErrorRef"/> is an opaque reference to the first
/// failure (normally <see cref="DiagnosticEvent.EventId"/>) and must not be overwritten by later evidence.
/// </summary>
public sealed record BatchEvidence
{
    public required string ProjectName { get; init; }
    public required string PipelineId { get; init; }
    public required string MappingHash { get; init; }
    public required string TargetKey { get; init; }
    public required string TargetInstance { get; init; }
    public required string TargetDatabase { get; init; }
    public required string TargetTable { get; init; }
    /// <summary>Complete label, never a suffix.</summary>
    public required string Label { get; init; }
    /// <summary>SHA-256 (lowercase hex) of the encoded, uncompressed batch payload; the existing TransferBatch.Digest convention.</summary>
    public required string Digest { get; init; }
    public required BatchRange Range { get; init; }
    /// <summary>Attempt number for this label, starting at 1. Zero means legacy/unknown, not a retry.</summary>
    public required int Attempt { get; init; }
    public required BatchEvidenceStage Stage { get; init; }
    public required BatchEvidenceSource Source { get; init; }
    public required DateTimeOffset ObservedAtUtc { get; init; }
    /// <summary>Raw remote status text, exactly as received (e.g. VISIBLE, COMMITTED, ABORTED, UNKNOWN).</summary>
    public string? RemoteState { get; init; }
    public string? TransactionId { get; init; }
    public BatchRowCounts? Rows { get; init; }
    public string? FirstErrorRef { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Append-only storage seam for <see cref="BatchEvidence"/>. The SQLite implementation is owned by A;
/// this optional capability interface is owned by I and its member signatures are frozen. Implementations
/// must not overwrite or delete observations, and must return them in append order.
/// </summary>
public interface IBatchEvidenceStore
{
    Task AppendAsync(BatchEvidence evidence, CancellationToken ct);
    Task<IReadOnlyList<BatchEvidence>> ListByLabelAsync(string projectName, string pipelineId, string label, CancellationToken ct);
    Task<IReadOnlyList<BatchEvidence>> ListByPipelineAsync(string projectName, string pipelineId, CancellationToken ct);
}