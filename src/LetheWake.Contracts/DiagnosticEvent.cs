namespace LetheWake.Contracts;

/// <summary>The pipeline stage in which an observation was recorded (R2 section 4, item 12).</summary>
public enum DiagnosticStage
{
    Unspecified = 0,
    Read = 1,
    ChannelWait = 2,
    Encode = 3,
    Compress = 4,
    Request = 5,
    Redirect = 6,
    Response = 7,
    Parse = 8,
    QueryState = 9,
    QueryHistory = 10,
    Validate = 11,
    Persist = 12
}

/// <summary>Stable classification of the failure attached to a diagnostic event; append-only.</summary>
public enum DiagnosticErrorCategory
{
    None = 0,
    Cancellation = 1,
    Timeout = 2,
    Network = 3,
    HttpStatus = 4,
    Authentication = 5,
    Permission = 6,
    Format = 7,
    ResponseParse = 8,
    RemoteRejected = 9,
    CountMismatch = 10,
    Validation = 11,
    LocalIo = 12,
    Unknown = 13
}

/// <summary>
/// One structured, already-redacted observation covering the request, redirect, response, parse,
/// state/history query and persistence stages. This is a log/perf/Agent seam only: it never decides
/// batch state. Correlate with the run/split/label/attempt and retain the first failure separately
/// from later follow-up events. <see cref="Summary"/> is produced through the whitelist redactor:
/// it must never contain credentials, connection strings, row data, ErrorURL or raw bodies.
/// </summary>
public sealed record DiagnosticEvent
{
    public required string EventId { get; init; }
    public required DateTimeOffset OccurredAtUtc { get; init; }
    public required DiagnosticStage Stage { get; init; }
    public DiagnosticErrorCategory ErrorCategory { get; init; }
    public string? ProjectName { get; init; }
    public string? PipelineId { get; init; }
    public string? RunId { get; init; }
    public string? SplitId { get; init; }
    public string? Label { get; init; }
    public int? Attempt { get; init; }
    public string? TransactionId { get; init; }
    /// <summary>Elapsed milliseconds for this stage; null when not measured, 0 is a measured zero.</summary>
    public double? DurationMs { get; init; }
    public string? ErrorCode { get; init; }
    /// <summary>Already-redacted, length-bounded summary. Never a raw server body or credential.</summary>
    public string? Summary { get; init; }
    public string? RetryReason { get; init; }
    public string? CancelReason { get; init; }
    /// <summary>Redacted node alias (e.g. be-node-1), never an address or credential.</summary>
    public string? NodeCode { get; init; }
    public int? HttpStatus { get; init; }
    /// <summary>Raw remote status text when an event reports one.</summary>
    public string? RemoteState { get; init; }
    public CompressionKind? Compression { get; init; }
    public long? LoadBytes { get; init; }
    public BatchRowCounts? Rows { get; init; }
    public string? ExceptionType { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Minimal sink seam for <see cref="DiagnosticEvent"/>. Implementations must be safe for concurrent
/// writers, must bound retention and must not enrich an event with sensitive raw data.
/// </summary>
public interface IDiagnosticEventSink
{
    void Record(DiagnosticEvent diagnosticEvent);
}