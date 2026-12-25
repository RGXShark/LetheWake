using System.Collections.Concurrent;
using System.Diagnostics;
using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Pipeline;

/// <summary>Lifecycle transition observed for a pooled transfer buffer. Ordering is total via <see cref="TransferBufferEvent.Sequence"/>.</summary>
public enum TransferBufferEventKind
{
    Rented,
    ReferenceAcquired,
    ReferenceReleased,
    Returned
}

/// <summary>One ordered pooled-buffer lifecycle event. Timestamp uses <see cref="Stopwatch.GetTimestamp"/>.</summary>
public readonly record struct TransferBufferEvent(
    long Sequence, long BufferId, TransferBufferEventKind Kind, int Length, long Timestamp);

/// <summary>An external (test/diagnostic) observation placed on the same ordered timeline as buffer events.</summary>
public readonly record struct TransferObservation(long Sequence, string Name, string? Detail, long Timestamp);

/// <summary>
/// Opt-in, per-run diagnostics. It is deliberately read-only to consumers (except <see cref="Mark"/>, which
/// only appends an observation) and is safe for concurrent writers. A fresh instance is meant for one run.
/// </summary>
public sealed class TransferRunDiagnostics
{
    private readonly ConcurrentQueue<TransferBufferEvent> _bufferEvents = new();
    private readonly ConcurrentQueue<TransferObservation> _observations = new();
    private readonly object _gate = new();
    private readonly List<Exception> _errors = [];
    private readonly List<string> _drainTimedOutLabels = [];
    private long _sequence;
    private long _nextBufferId;
    private long _buffersRented;
    private long _buffersReturned;
    private long _referencesAcquired;
    private long _referencesReleased;
    private long _referencesOutstanding;
    private Exception? _firstError;
    private string? _stopReason;
    private int _inFlightAtStop = -1;
    private bool _drainBudgetExceeded;
    private long _evidenceAwareSends;

    public long Sequence => Interlocked.Read(ref _sequence);
    public long BuffersRented => Interlocked.Read(ref _buffersRented);
    public long BuffersReturned => Interlocked.Read(ref _buffersReturned);
    public long BuffersOutstanding => BuffersRented - BuffersReturned;
    public long ReferencesAcquired => Interlocked.Read(ref _referencesAcquired);
    public long ReferencesReleased => Interlocked.Read(ref _referencesReleased);
    public long ReferencesOutstanding => Interlocked.Read(ref _referencesOutstanding);
    /// <summary>Number of sends that went through an <c>IEvidenceAwareBatchSink</c> batch target.</summary>
    public long EvidenceAwareSends => Interlocked.Read(ref _evidenceAwareSends);
    public IReadOnlyList<TransferBufferEvent> BufferEvents => _bufferEvents.ToArray();
    public IReadOnlyList<TransferObservation> Observations => _observations.ToArray();

    public Exception? FirstError
    {
        get
        {
            lock (_gate) return _firstError;
        }
    }

    public IReadOnlyList<Exception> Errors
    {
        get
        {
            lock (_gate) return _errors.ToArray();
        }
    }

    public string? StopReason
    {
        get
        {
            lock (_gate) return _stopReason;
        }
    }

    public int InFlightAtStop
    {
        get
        {
            lock (_gate) return _inFlightAtStop;
        }
    }

    public bool DrainBudgetExceeded
    {
        get
        {
            lock (_gate) return _drainBudgetExceeded;
        }
    }

    public IReadOnlyList<string> DrainTimedOutLabels
    {
        get
        {
            lock (_gate) return _drainTimedOutLabels.ToArray();
        }
    }

    /// <summary>Append a named observation to the ordered timeline and return its sequence number.</summary>
    public long Mark(string name, string? detail = null)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        _observations.Enqueue(new TransferObservation(sequence, name, detail, Stopwatch.GetTimestamp()));
        return sequence;
    }

    internal long RegisterRented(int length)
    {
        var id = Interlocked.Increment(ref _nextBufferId);
        Interlocked.Increment(ref _buffersRented);
        Interlocked.Increment(ref _referencesOutstanding);
        Append(id, TransferBufferEventKind.Rented, length);
        return id;
    }

    internal void RegisterReferenceAcquired(long bufferId, int length)
    {
        Interlocked.Increment(ref _referencesAcquired);
        Interlocked.Increment(ref _referencesOutstanding);
        Append(bufferId, TransferBufferEventKind.ReferenceAcquired, length);
    }

    internal void RegisterReferenceReleased(long bufferId, int length)
    {
        Interlocked.Increment(ref _referencesReleased);
        Interlocked.Decrement(ref _referencesOutstanding);
        Append(bufferId, TransferBufferEventKind.ReferenceReleased, length);
    }

    internal void RegisterReturned(long bufferId, int length)
    {
        Interlocked.Increment(ref _buffersReturned);
        Append(bufferId, TransferBufferEventKind.Returned, length);
    }

    internal void RegisterEvidenceAwareSend() => Interlocked.Increment(ref _evidenceAwareSends);

    internal void RecordFirstError(Exception error)
    {
        lock (_gate)
        {
            _firstError ??= error;
            _errors.Add(error);
        }
    }

    internal void RecordSecondaryError(Exception error)
    {
        lock (_gate) _errors.Add(error);
    }

    internal void ReportStopping(string reason, int inFlightAtStop)
    {
        lock (_gate)
        {
            _stopReason ??= reason;
            if (_inFlightAtStop < 0) _inFlightAtStop = inFlightAtStop;
        }
    }

    internal void ReportDrainBudgetExceeded(IReadOnlyList<string> labels)
    {
        lock (_gate)
        {
            _drainBudgetExceeded = true;
            _drainTimedOutLabels.Clear();
            _drainTimedOutLabels.AddRange(labels);
        }
    }

    private void Append(long bufferId, TransferBufferEventKind kind, int length) =>
        _bufferEvents.Enqueue(new TransferBufferEvent(
            Interlocked.Increment(ref _sequence), bufferId, kind, length, Stopwatch.GetTimestamp()));
}

/// <summary>
/// Optional per-run transfer settings. The record is deliberately constructed with init-only fields so one
/// instance can be shared by a test run. Because the legacy <c>SyncEngineService</c> call sites do not accept
/// options yet, <see cref="Use"/> installs them in an ambient async-local scope for the duration of a run.
/// </summary>
public sealed record TransferRunOptions
{
    public static TransferRunOptions Default { get; } = new();

    /// <summary>Time allowed for already-dispatched requests to finish after dispatch has been stopped.</summary>
    public TimeSpan DrainBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Optional structured diagnostic-event receiver (01-I seam).</summary>
    public IDiagnosticEventSink? DiagnosticEvents { get; init; }

    /// <summary>Optional per-run observable counters/timeline. Never shared between runs.</summary>
    public TransferRunDiagnostics? Trace { get; init; }

    /// <summary>
    /// W1-01 trusted plan binding derived from one <see cref="ExecutionSnapshot"/>. When present the pipeline
    /// never mixes this identity with freshly parsed config/table objects, and recovery/evidence calls use the
    /// same binding's <see cref="ExecutionPlanBinding.ExpectedTarget"/> and <see cref="ExecutionPlanBinding.Stream"/>.
    /// Required whenever <see cref="RecoveryCoordinator"/> is supplied.
    /// </summary>
    public ExecutionPlanBinding? ExecutionBinding { get; init; }

    /// <summary>
    /// 05-C2 sole recovery / retry authority. When present the legacy inline reconciliation is not used:
    /// <see cref="IRecoveryCoordinator.BeginRunAsync"/> replaces it and <see cref="IRecoveryCoordinator.DecideAsync"/>
    /// is asked after every transport outcome. Only its explicit actions are executed.
    /// </summary>
    public IRecoveryCoordinator? RecoveryCoordinator { get; init; }

    private static readonly AsyncLocal<TransferRunOptions?> s_current = new();

    public static TransferRunOptions? Current => s_current.Value;

    /// <summary>Install <paramref name="options"/> for the calling async flow; restores the previous scope on dispose.</summary>
    public static IDisposable Use(TransferRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var scope = new Scope(Current, PooledBufferScope.Current);
        s_current.Value = options;
        PooledBufferScope.Set(options.Trace);
        return scope;
    }

    private sealed class Scope(TransferRunOptions? previous, TransferRunDiagnostics? previousTrace) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            s_current.Value = previous;
            PooledBufferScope.Set(previousTrace);
        }
    }
}