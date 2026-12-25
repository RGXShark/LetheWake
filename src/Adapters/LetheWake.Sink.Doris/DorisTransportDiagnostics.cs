using LetheWake.Contracts;

namespace LetheWake.Sink.Doris;

/// <summary>
/// Bounded, append-only diagnostic events for one transport operation. Summaries are machine
/// codes only: never the raw response body, credentials, Authorization, ErrorURL or a URL.
/// The first error event id is pinned and later successes never replace it.
/// </summary>
internal sealed class DorisDiagnosticCollector
{
    private const int MaxEvents = 32;
    private readonly IDiagnosticEventSink? _sink;
    private readonly List<DiagnosticEvent> _events = [];
    private readonly string? _label;
    private readonly CompressionKind? _compression;
    private readonly long? _loadBytes;

    public DorisDiagnosticCollector(
        IDiagnosticEventSink? sink,
        string? label,
        CompressionKind? compression,
        long? loadBytes)
    {
        _sink = sink;
        _label = label;
        _compression = compression;
        _loadBytes = loadBytes;
    }

    public IReadOnlyList<DiagnosticEvent> Events => _events;
    public string? FirstErrorRef { get; private set; }
    public string? FirstErrorCode { get; private set; }

    public DiagnosticEvent Add(
        DiagnosticStage stage,
        DiagnosticErrorCategory category,
        string? errorCode,
        int? httpStatus = null,
        string? remoteState = null,
        string? transactionId = null,
        string? exceptionType = null,
        long? loadBytes = null,
        BatchRowCounts? rows = null)
    {
        var diagnosticEvent = new DiagnosticEvent
        {
            EventId = Guid.NewGuid().ToString("N"),
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Stage = stage,
            ErrorCategory = category,
            ErrorCode = errorCode,
            Label = _label,
            HttpStatus = httpStatus,
            RemoteState = remoteState,
            TransactionId = transactionId,
            Compression = _compression,
            LoadBytes = loadBytes ?? _loadBytes,
            Rows = rows,
            ExceptionType = exceptionType,
            // Whitelist: a machine code only. No message text, body or URL may enter diagnostics.
            Summary = errorCode
        };

        if (category != DiagnosticErrorCategory.None && FirstErrorRef is null)
        {
            FirstErrorRef = diagnosticEvent.EventId;
            FirstErrorCode = errorCode;
        }

        if (_events.Count < MaxEvents)
        {
            _events.Add(diagnosticEvent);
            _sink?.Record(diagnosticEvent);
        }

        return diagnosticEvent;
    }
}
