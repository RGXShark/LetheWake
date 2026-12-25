using LetheWake.Contracts;

namespace LetheWake.Tests;

/// <summary>
/// Append-only in-memory stand-in for the SQLite <see cref="IBatchEvidenceStore"/>. Shared W1 test
/// facility: it returns snapshot arrays so callers cannot mutate stored observations, and a later
/// append never rewrites or removes an earlier record.
/// </summary>
internal sealed class InMemoryBatchEvidenceStore : IBatchEvidenceStore
{
    private readonly object _gate = new();
    private readonly List<BatchEvidence> _items = [];

    public Task AppendAsync(BatchEvidence evidence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _items.Add(evidence);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BatchEvidence>> ListByLabelAsync(
        string projectName, string pipelineId, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<BatchEvidence>>(_items
                .Where(e => e.ProjectName == projectName && e.PipelineId == pipelineId && e.Label == label)
                .ToArray());
        }
    }

    public Task<IReadOnlyList<BatchEvidence>> ListByPipelineAsync(
        string projectName, string pipelineId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<BatchEvidence>>(_items
                .Where(e => e.ProjectName == projectName && e.PipelineId == pipelineId)
                .ToArray());
        }
    }

    public IReadOnlyList<BatchEvidence> Snapshot()
    {
        lock (_gate)
        {
            return _items.ToArray();
        }
    }
}

/// <summary>Thread-safe in-memory recording sink for diagnostic events used by contract tests.</summary>
internal sealed class InMemoryDiagnosticEventSink : IDiagnosticEventSink
{
    private readonly object _gate = new();
    private readonly List<DiagnosticEvent> _events = [];

    public void Record(DiagnosticEvent diagnosticEvent)
    {
        ArgumentNullException.ThrowIfNull(diagnosticEvent);
        lock (_gate)
        {
            _events.Add(diagnosticEvent);
        }
    }

    public IReadOnlyList<DiagnosticEvent> Snapshot()
    {
        lock (_gate)
        {
            return _events.ToArray();
        }
    }
}