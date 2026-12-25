using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Thread-safe, event-count-bounded <see cref="IDiagnosticEventSink"/> for one run/timeline.
/// <para>
/// Every event is sanitized through <see cref="DiagnosticEventRedactor"/> before it is retained. The first
/// failure (first event with an error category or error code) is pinned: later follow-up events never
/// replace or mutate it, and when the capacity is exceeded the earliest non-first-error event is dropped so
/// the first failure survives the ring. Dropped events are counted.
/// </para>
/// </summary>
public sealed class DiagnosticEventBuffer : IDiagnosticEventSink
{
    private readonly Lock _gate = new();
    private readonly List<DiagnosticEvent> _events;
    private DiagnosticEvent? _firstError;
    private long _recorded;
    private long _dropped;

    public DiagnosticEventBuffer(int capacity = DiagnosticEventLimits.DefaultCapacity)
    {
        if (capacity < DiagnosticEventLimits.MinimumCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        Capacity = capacity;
        _events = new List<DiagnosticEvent>(Math.Min(capacity, 64));
    }

    public int Capacity { get; }

    /// <summary>Number of <see cref="Record"/> calls that were accepted (sanitized) so far.</summary>
    public long Recorded
    {
        get
        {
            lock (_gate) return _recorded;
        }
    }

    /// <summary>Number of retained events evicted (or rejected because capacity was reserved for the pinned first error).</summary>
    public long Dropped
    {
        get
        {
            lock (_gate) return _dropped;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate) return _events.Count;
        }
    }

    /// <summary>The first failure of this timeline; never overwritten by later events. Null when none was seen.</summary>
    public DiagnosticEvent? FirstError
    {
        get
        {
            lock (_gate) return _firstError;
        }
    }

    /// <summary>Reference id of <see cref="FirstError"/> (use as <c>BatchEvidence.FirstErrorRef</c>).</summary>
    public string? FirstErrorRef => FirstError?.EventId;

    /// <summary>Retained events in append order (a snapshot copy; mutating it cannot change the buffer).</summary>
    public IReadOnlyList<DiagnosticEvent> Snapshot()
    {
        lock (_gate) return _events.ToArray();
    }

    /// <summary>Retained events after the first failure (first failure excluded), in append order.</summary>
    public IReadOnlyList<DiagnosticEvent> FollowUps()
    {
        lock (_gate)
        {
            return _events.Where(e => !ReferenceEquals(e, _firstError)).ToArray();
        }
    }

    /// <summary>Searches retained events by their stable reference id.</summary>
    public DiagnosticEvent? Find(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return null;
        lock (_gate)
        {
            return _events.FirstOrDefault(e => string.Equals(e.EventId, eventId, StringComparison.Ordinal));
        }
    }

    public void Record(DiagnosticEvent diagnosticEvent)
    {
        ArgumentNullException.ThrowIfNull(diagnosticEvent);
        var sanitized = DiagnosticEventRedactor.Sanitize(diagnosticEvent);
        lock (_gate)
        {
            _recorded++;
            PipelineMetrics.DiagnosticRecorded();
            if (_firstError is null && DiagnosticEventRoles.IsFailure(sanitized))
            {
                _firstError = sanitized;
            }

            if (_events.Count < Capacity)
            {
                _events.Add(sanitized);
                return;
            }

            // Full: drop the earliest event that is not the pinned first failure, keeping chronological order.
            var drop = -1;
            for (var index = 0; index < _events.Count; index++)
            {
                if (!ReferenceEquals(_events[index], _firstError))
                {
                    drop = index;
                    break;
                }
            }

            if (drop < 0)
            {
                _dropped++;
                PipelineMetrics.DiagnosticDropped();
                return;
            }

            _events.RemoveAt(drop);
            _dropped++;
            PipelineMetrics.DiagnosticDropped();
            _events.Add(sanitized);
        }
    }
}