using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Correlation ids of one diagnostic timeline (run / pipeline / split / label / attempt / transaction).
/// A producer stamps every event of one logical operation with the same correlation so the first failure and
/// its later follow-ups can be reconstructed as one timeline without putting free-form text into the event.
/// </summary>
public sealed record DiagnosticEventCorrelation
{
    public string? ProjectName { get; init; }
    public string? PipelineId { get; init; }
    public string? RunId { get; init; }
    public string? SplitId { get; init; }
    public string? Label { get; init; }
    public int? Attempt { get; init; }
    public string? TransactionId { get; init; }

    /// <summary>Stamps the correlation fields on an event; a null correlation member keeps the event value.</summary>
    public DiagnosticEvent Apply(DiagnosticEvent diagnosticEvent)
    {
        ArgumentNullException.ThrowIfNull(diagnosticEvent);
        return diagnosticEvent with
        {
            ProjectName = ProjectName ?? diagnosticEvent.ProjectName,
            PipelineId = PipelineId ?? diagnosticEvent.PipelineId,
            RunId = RunId ?? diagnosticEvent.RunId,
            SplitId = SplitId ?? diagnosticEvent.SplitId,
            Label = Label ?? diagnosticEvent.Label,
            Attempt = Attempt ?? diagnosticEvent.Attempt,
            TransactionId = TransactionId ?? diagnosticEvent.TransactionId
        };
    }

    /// <summary>Correlation for a whole run (no split/label yet).</summary>
    public static DiagnosticEventCorrelation ForRun(string? projectName, string? pipelineId, string runId) => new()
    {
        ProjectName = projectName,
        PipelineId = pipelineId,
        RunId = runId
    };

    /// <summary>Narrow a run-level correlation to one split/label/attempt.</summary>
    public DiagnosticEventCorrelation WithSplit(string splitId, string? label = null, int? attempt = null) => this with
    {
        SplitId = splitId,
        Label = label ?? Label,
        Attempt = attempt ?? Attempt
    };

    public DiagnosticEventCorrelation WithTransaction(string? transactionId) => this with { TransactionId = transactionId };
}

/// <summary>Stable event-id factory used to correlate <c>BatchEvidence.FirstErrorRef</c> with a diagnostic event.</summary>
public static class DiagnosticEventIds
{
    /// <summary>Creates a new opaque event reference id (never derived from data or credentials).</summary>
    public static string NewEventId() => "evt-" + Guid.NewGuid().ToString("N");
}

/// <summary>Classification helpers for diagnostic events (read-only; they never decide batch state).</summary>
public static class DiagnosticEventRoles
{
    /// <summary>An event denotes a failure when it has an error category other than None or a non-blank error code.</summary>
    public static bool IsFailure(DiagnosticEvent diagnosticEvent) =>
        diagnosticEvent.ErrorCategory != DiagnosticErrorCategory.None ||
        !string.IsNullOrWhiteSpace(diagnosticEvent.ErrorCode);
}