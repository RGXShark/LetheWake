using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// A sanitized diagnostic produced by a budgeted recovery scan. It carries a machine code, the exact
/// batch label and only the exception type/HResult: exception messages can include remote response
/// bodies or credentials and are never copied into the scan state.
/// </summary>
public sealed record RecoveryScanIssue
{
    public required string Code { get; init; }
    public string? Label { get; init; }
    public string? ExceptionType { get; init; }
    public int? HResult { get; init; }
    public DateTimeOffset ObservedAtUtc { get; init; }
}

/// <summary>
/// Durable progress of one budgeted recovery scan round for one trusted pipeline identity. The round
/// is identified by <see cref="SetFingerprint"/>: a SHA-256 over the ordered open-batch anchors (label,
/// stage, digest, range, binding). <see cref="ScanSetFingerprint"/> is set only when the whole round has
/// been probed and covers every open batch's label + stage + evidence version, so any change of the set
/// or of one evidence version invalidates the completed round.
/// </summary>
public sealed record RecoveryScanProgress
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public string SetFingerprint { get; init; } = "";
    public string? ScanSetFingerprint { get; init; }
    public int BatchCount { get; init; }
    public int NextIndex { get; init; }
    public int QueriesUsed { get; init; }
    public int Passes { get; init; }
    public bool Complete { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public IReadOnlyList<RecoveryBatchSnapshot> Snapshots { get; init; } = [];
    public IReadOnlyList<RecoveryScanIssue> Issues { get; init; } = [];
}

/// <summary>
/// Diagnostic view of the most recent <see cref="RecoveryCoordinationService.BeginRunAsync"/> scan:
/// cursor position, fingerprints, labels actually probed in that round and sanitized issues.
/// </summary>
public sealed record RecoveryScanState
{
    public string? SetFingerprint { get; init; }
    public string? ScanSetFingerprint { get; init; }
    public int BatchCount { get; init; }
    public int NextIndex { get; init; }
    public int QueriesUsed { get; init; }
    public int QueriesThisPass { get; init; }
    public int Passes { get; init; }
    public bool Complete { get; init; }
    public bool BudgetExhausted { get; init; }
    public bool Invalidated { get; init; }
    public string? InvalidationCode { get; init; }
    public IReadOnlyList<string> ScannedLabels { get; init; } = [];
    public IReadOnlyList<RecoveryScanIssue> Issues { get; init; } = [];
    public IReadOnlyList<RecoveryBatchSnapshot> Snapshots { get; init; } = [];
}

/// <summary>
/// Optional capability: durable per-identity recovery scan progress. SQLite implements it in
/// <c>SqliteStateStore.RecoveryScan.cs</c>; a store without the capability falls back to a process-local
/// progress store keyed by the store instance (same-process resume only).
/// </summary>
public interface IRecoveryScanProgressStore
{
    Task<RecoveryScanProgress?> GetRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct);

    Task SaveRecoveryScanProgressAsync(PipelineIdentity identity, RecoveryScanProgress progress, CancellationToken ct);

    Task DeleteRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct);
}