namespace LetheWake.Contracts;

/// <summary>
/// Stage of one measured transfer step. Append-only: existing values must never be renumbered.
/// </summary>
public enum RunStageKind
{
    Read = 1,
    Encode = 2,
    Compress = 3,
    Upload = 4,
    Confirm = 5,
    QueryState = 6,
    Persist = 7
}

/// <summary>
/// One observed stage sample. <see cref="DurationMs"/> is a measured duration (0 is a measured zero);
/// absent counters stay null and must never be replaced by 0.
/// </summary>
public sealed record RunStageSample
{
    public required RunStageKind Stage { get; init; }
    public required double DurationMs { get; init; }
    public long? Rows { get; init; }
    public long? RawBytes { get; init; }
    public long? CompressedBytes { get; init; }
    public string? Label { get; init; }
    public int? Attempt { get; init; }
}

/// <summary>
/// Aggregated stage latency. When no sample was collected, <see cref="Collected"/> is false and every
/// duration field is null; duration fields are never a fabricated 0 and parallel stages are not summed.
/// </summary>
public sealed record RunStageMetricSummary
{
    public required RunStageKind Stage { get; init; }
    public bool Collected { get; init; }
    public int SampleCount { get; init; }
    public double? TotalDurationMs { get; init; }
    public double? P50Ms { get; init; }
    public double? P95Ms { get; init; }
    public double? P99Ms { get; init; }
}

/// <summary>
/// Run-linked diagnostic summary. Raw byte, compressed byte and row counters are observed totals;
/// <see cref="Events"/> and stage samples are bounded by the collector implementation.
/// </summary>
public sealed record RunDiagnosticSummary
{
    public required string RunId { get; init; }
    public string? ProjectName { get; init; }
    public string? TableName { get; init; }
    public string? PipelineId { get; init; }
    public SyncMode? Mode { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? FinishedAtUtc { get; init; }
    public bool Succeeded { get; init; }
    public string? FirstErrorCode { get; init; }
    public DiagnosticErrorCategory? FirstErrorCategory { get; init; }
    public string? FirstErrorSummary { get; init; }
    public DateTimeOffset? FirstErrorAtUtc { get; init; }
    public string? CompressionIntent { get; init; }
    public CompressionKind? EffectiveCompression { get; init; }
    public string? CompressionDegradedReason { get; init; }
    public int BatchesAttempted { get; init; }
    public int BatchesVerified { get; init; }
    public int Retries { get; init; }
    public long RawBytes { get; init; }
    public long CompressedBytes { get; init; }
    public long RowsRead { get; init; }
    public long RowsLoaded { get; init; }
    public IReadOnlyList<RunStageMetricSummary> StageSummaries { get; init; } = [];
    public IReadOnlyList<DiagnosticEvent> Events { get; init; } = [];
    public int DroppedEvents { get; init; }
    public string? RetentionScope { get; init; }
}

/// <summary>
/// Process-local run diagnostics collector shared by hosts, the transfer pipeline hook and the
/// diagnostics API. Implementations must be safe for concurrent writers and must bound retention.
/// </summary>
public interface IRunDiagnosticsCollector
{
    void BeginRun(RunDiagnosticSummary summary);
    void RecordEvent(string runId, DiagnosticEvent diagnosticEvent);
    void RecordStage(string runId, RunStageSample sample);
    RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary);
    RunDiagnosticSummary? GetRun(string runId);
    IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100);
    RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null);
}

/// <summary>
/// Aggregate view over a bounded set of completed runs (newest retention only). Stage summaries are
/// per stage; missing/stage-uncollected values stay null instead of a manufactured zero.
/// </summary>
public sealed record RunMetricsSnapshot
{
    public string? ProjectName { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; }
    public int TotalRuns { get; init; }
    public int SucceededRuns { get; init; }
    public int FailedRuns { get; init; }
    public int BatchesAttempted { get; init; }
    public int BatchesVerified { get; init; }
    public int Retries { get; init; }
    public long RawBytes { get; init; }
    public long CompressedBytes { get; init; }
    public long RowsRead { get; init; }
    public long RowsLoaded { get; init; }
    public IReadOnlyList<RunStageMetricSummary> StageSummaries { get; init; } = [];
    public string? RetentionScope { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Append-only local recovery audit row. String fields without a trailing '?' are non-null; callers
/// use an empty string where a dimension is legitimately not applicable. Details must be sanitized.
/// </summary>
public sealed record RecoveryAuditEntry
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
/// Optional durable recovery audit seam. It is an additive extension and does not change the
/// existing <see cref="IStateStore"/> or <see cref="IRecoveryStore"/> contracts.
/// </summary>
public interface IRecoveryAuditStore
{
    Task AppendRecoveryAuditAsync(RecoveryAuditEntry entry, CancellationToken ct);

    /// <summary>Returns matching entries in newest-first order (OccurredAtUtc desc, AuditId desc).</summary>
    Task<IReadOnlyList<RecoveryAuditEntry>> ListRecoveryAuditAsync(string projectName, string? pipelineId,
        string? label, int limit, CancellationToken ct);
}

/// <summary>
/// One column whose current or projected mapping differs (or could not be resolved). Current refers
/// to the saved mapping, Projected to the draft/preview; null means the value was not observed.
/// </summary>
public sealed record MappingColumnChange
{
    public required string SourceColumn { get; init; }
    public string? CurrentTargetType { get; init; }
    public string? ProjectedTargetType { get; init; }
    public int? CurrentPrecision { get; init; }
    public int? ProjectedPrecision { get; init; }
    public int? CurrentScale { get; init; }
    public int? ProjectedScale { get; init; }
    public bool? CurrentConfirmed { get; init; }
    public bool? ProjectedConfirmed { get; init; }
    public MappingRuleSource? CurrentRuleSource { get; init; }
    public MappingRuleSource? ProjectedRuleSource { get; init; }
    public bool? IsLossy { get; init; }
    public string? WarningCode { get; init; }
    public string? BlockerCode { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Consequence of saving a projected mapping for a pipeline that may already have persisted work.
/// WarningCode is a machine code, absent when saving is impact-free.
/// </summary>
public sealed record MappingImpactSummary
{
    public bool HasExistingWatermark { get; init; }
    public int OpenBatchCount { get; init; }
    public int PendingOperationCount { get; init; }
    public bool MappingHashWillChange { get; init; }
    public string? CurrentMappingHash { get; init; }
    public string? ProjectedMappingHash { get; init; }
    public string? WarningCode { get; init; }
}
