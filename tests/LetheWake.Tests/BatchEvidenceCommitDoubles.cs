using LetheWake.Contracts;

namespace LetheWake.Tests;

/// <summary>
/// In-memory stand-in for the optional <see cref="IBatchEvidenceCommitter"/> plus the append-only
/// <see cref="IBatchEvidenceStore"/>. It demonstrates the W0 contract semantics only: there is no
/// SQLite, no WAL and no recovery adjudication here.
///
/// Three views are maintained atomically under the same lock:
/// - <see cref="_history"/> is the append-only audit view (both commits and legacy appends) read by
///   <see cref="ListByLabelAsync"/>, <see cref="ListByPipelineAsync"/> and <see cref="Snapshot"/>.
/// - <see cref="_versionedEvidence"/> is the recovery-input view read by <see cref="QueryAsync"/>. Only
///   a successful versioned <see cref="CommitAsync"/> writes it.
/// - <see cref="_unversionedEvidence"/> is the legacy observation view read by
///   <see cref="QueryUnversionedLegacyAsync"/>. Only <see cref="AppendAsync"/> writes it, so a caller can
///   recognise pre-versioning evidence conservatively instead of treating it as absent.
///
/// Validation is delegated exclusively to <see cref="BatchEvidenceCommitRules.ValidateCommit"/>. All
/// mutations happen under one lock only after validation, the idempotency check, the optimistic version
/// check and the injection point, so an injected failure leaves every view unchanged together.
/// </summary>
internal sealed class InMemoryBatchEvidenceCommitter : IBatchEvidenceStore, IBatchEvidenceCommitter
{
    private readonly object _gate = new();
    private readonly List<BatchEvidence> _history = [];
    private readonly List<BatchEvidence> _versionedEvidence = [];
    private readonly List<BatchEvidence> _unversionedEvidence = [];
    private readonly Dictionary<BatchEvidenceStream, BatchEvidenceCommittedState> _states = [];
    private readonly Dictionary<IdempotencyScope, CommittedCommit> _idempotency = [];

    /// <summary>Optional test hook called after validation and version checks and before any state change;
    /// throwing simulates a crash/interruption of the single transaction. Nothing may have been written when
    /// it throws, and a genuine retry must still be able to apply the commit.</summary>
    public Func<BatchEvidenceCommit, Exception?>? FaultBeforeApply { get; set; }

    // ----- IBatchEvidenceStore: legacy, append-only and UNVERSIONED. AppendAsync never creates a version. -----

    public Task AppendAsync(BatchEvidence evidence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            _history.Add(evidence);
            _unversionedEvidence.Add(evidence);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BatchEvidence>> ListByLabelAsync(
        string projectName, string pipelineId, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<BatchEvidence>>(_history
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
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<BatchEvidence>>(_history
                .Where(e => e.ProjectName == projectName && e.PipelineId == pipelineId)
                .ToArray());
        }
    }

    // ----- IBatchEvidenceCommitter: atomic commit, version read-back, typed recovery-input query. -----

    public Task<BatchEvidenceCommitResult> CommitAsync(BatchEvidenceCommit commit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();

            // The single validation entry point. Do not repeat any of its checks in this stand-in.
            var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
            if (invalid is not null)
            {
                return Task.FromResult(new BatchEvidenceCommitResult
                {
                    Outcome = BatchEvidenceCommitOutcome.Conflict,
                    Version = KnownVersionOrZero(commit),
                    ConflictCode = invalid
                });
            }

            var stream = BatchEvidenceStream.For(commit.Identity, commit.Evidence.Label);
            var current = _states.TryGetValue(stream, out var state) ? state.Version : 0;
            var scope = new IdempotencyScope(stream, commit.IdempotencyKey);

            // Idempotency is checked BEFORE ExpectedVersion: a verbatim replay of an already applied commit
            // returns the original version even though the stream has moved on. The whole commit record
            // (including ExpectedTarget and the original ExpectedVersion) is part of the content equality.
            if (_idempotency.TryGetValue(scope, out var prior))
            {
                return Task.FromResult(prior.Commit == commit
                    ? new BatchEvidenceCommitResult { Outcome = BatchEvidenceCommitOutcome.Duplicate, Version = prior.Version }
                    : new BatchEvidenceCommitResult
                    {
                        Outcome = BatchEvidenceCommitOutcome.Conflict, Version = current,
                        ConflictCode = BatchEvidenceCommitCodes.IdempotencyConflict
                    });
            }

            if (commit.ExpectedVersion != current)
            {
                return Task.FromResult(new BatchEvidenceCommitResult
                {
                    Outcome = BatchEvidenceCommitOutcome.Conflict, Version = current,
                    ConflictCode = BatchEvidenceCommitCodes.VersionConflict
                });
            }

            // Fault injection point. From here to the end there is NO await and NO throw path: the
            // versioned evidence, the audit history, the committed state and the idempotency record become
            // visible together, or not at all. No collection has been touched before this point.
            if (FaultBeforeApply?.Invoke(commit) is { } fault) throw fault;

            var next = checked(current + 1);
            _history.Add(commit.Evidence);
            _versionedEvidence.Add(commit.Evidence);
            _states[stream] = new BatchEvidenceCommittedState
            {
                Stream = stream,
                Version = next,
                Evidence = commit.Evidence,
                Batch = commit.Batch,
                CommittedAtUtc = DateTimeOffset.UtcNow
            };
            _idempotency[scope] = new CommittedCommit(commit, next);
            return Task.FromResult(new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Applied, Version = next
            });
        }
    }

    public Task<BatchEvidenceCommittedState?> ReadStateAsync(BatchEvidenceStream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_states.TryGetValue(stream, out var state) ? state : null);
        }
    }

    /// <summary>Recovery-input query: versioned commit evidence only. Legacy <see cref="AppendAsync"/>
    /// observations are deliberately invisible here because they never changed a version.</summary>
    public Task<IReadOnlyList<BatchEvidence>> QueryAsync(BatchEvidenceQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(BatchEvidenceQueryMatcher.Apply(query, _versionedEvidence.ToArray()));
        }
    }

    /// <summary>Legacy observation query: only unversioned <see cref="AppendAsync"/> records. A conservative
    /// caller can detect pre-versioning evidence here instead of assuming it does not exist.</summary>
    public Task<IReadOnlyList<BatchEvidence>> QueryUnversionedLegacyAsync(BatchEvidenceQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(BatchEvidenceQueryMatcher.Apply(query, _unversionedEvidence.ToArray()));
        }
    }

    /// <summary>Full append-only observation log (both versioned commits and legacy appends; test
    /// inspection only, never a recovery input).</summary>
    public IReadOnlyList<BatchEvidence> Snapshot()
    {
        lock (_gate)
        {
            return _history.ToArray();
        }
    }

    private long KnownVersionOrZero(BatchEvidenceCommit? commit)
    {
        if (commit?.Identity is null || commit.Evidence is null)
        {
            return 0;
        }

        var stream = BatchEvidenceStream.For(commit.Identity, commit.Evidence.Label);
        return _states.TryGetValue(stream, out var state) ? state.Version : 0;
    }

    private readonly record struct IdempotencyScope(BatchEvidenceStream Stream, string Key);

    private sealed record CommittedCommit(BatchEvidenceCommit Commit, long Version);
}