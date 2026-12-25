using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// An IStateStore/IRecoveryStore decorator that also exposes the optional atomic evidence capability. The
/// in-memory committer is test-only and enforces the frozen single-commit validation + version/idempotency rules.
/// </summary>
internal sealed class W1C1EvidenceStateStore(SqliteStateStore inner, TransferRunDiagnostics trace)
    : W1C1RecordingStateStore(inner, trace), IBatchEvidenceCommitter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, StreamState> _streams = new(StringComparer.Ordinal);
    private readonly List<BatchEvidenceCommit> _commits = [];

    public bool ForceConflict { get; set; }

    public IReadOnlyList<BatchEvidenceCommit> Commits
    {
        get
        {
            lock (_gate) return _commits.ToArray();
        }
    }

    private sealed class StreamState
    {
        public long Version;
        public BatchEvidenceCommittedState? Last;
        public readonly Dictionary<string, (BatchEvidenceCommit Commit, long Version)> Idempotency = new(StringComparer.Ordinal);
        public readonly List<BatchEvidence> Evidences = [];
    }

    private static string Key(BatchEvidenceStream stream) =>
        string.Join('\u0000', stream.ProjectName, stream.PipelineId, stream.MappingHash, stream.TargetKey, stream.Label);

    public Task<BatchEvidenceCommitResult> CommitAsync(BatchEvidenceCommit commit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (ForceConflict)
            {
                return Task.FromResult(new BatchEvidenceCommitResult
                {
                    Outcome = BatchEvidenceCommitOutcome.Conflict,
                    Version = 0,
                    ConflictCode = BatchEvidenceCommitCodes.VersionConflict
                });
            }

            var stream = BatchEvidenceStream.For(commit.Identity, commit.Evidence.Label);
            if (!_streams.TryGetValue(Key(stream), out var state))
            {
                state = new StreamState();
                _streams[Key(stream)] = state;
            }

            var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
            if (invalid is not null)
            {
                return Task.FromResult(new BatchEvidenceCommitResult
                {
                    Outcome = BatchEvidenceCommitOutcome.Conflict,
                    Version = state.Version,
                    ConflictCode = invalid
                });
            }

            if (state.Idempotency.TryGetValue(commit.IdempotencyKey, out var prior))
            {
                return Task.FromResult(prior.Commit == commit
                    ? new BatchEvidenceCommitResult { Outcome = BatchEvidenceCommitOutcome.Duplicate, Version = prior.Version }
                    : new BatchEvidenceCommitResult
                    {
                        Outcome = BatchEvidenceCommitOutcome.Conflict,
                        Version = state.Version,
                        ConflictCode = BatchEvidenceCommitCodes.IdempotencyConflict
                    });
            }

            if (commit.ExpectedVersion != state.Version)
            {
                return Task.FromResult(new BatchEvidenceCommitResult
                {
                    Outcome = BatchEvidenceCommitOutcome.Conflict,
                    Version = state.Version,
                    ConflictCode = BatchEvidenceCommitCodes.VersionConflict
                });
            }

            state.Version++;
            state.Last = new BatchEvidenceCommittedState
            {
                Stream = stream,
                Version = state.Version,
                Evidence = commit.Evidence,
                Batch = commit.Batch,
                CommittedAtUtc = DateTimeOffset.UtcNow
            };
            state.Idempotency[commit.IdempotencyKey] = (commit, state.Version);
            state.Evidences.Add(commit.Evidence);
            _commits.Add(commit);
            return Task.FromResult(new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Applied,
                Version = state.Version
            });
        }
    }

    public Task<BatchEvidenceCommittedState?> ReadStateAsync(BatchEvidenceStream stream, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_streams.TryGetValue(Key(stream), out var state) ? state.Last : null);
        }
    }

    public Task<IReadOnlyList<BatchEvidence>> QueryAsync(BatchEvidenceQuery query, CancellationToken ct)
    {
        lock (_gate)
        {
            var result = new List<BatchEvidence>();
            foreach (var state in _streams.Values)
            {
                foreach (var evidence in state.Evidences)
                {
                    if (!BatchEvidenceQueryMatcher.Matches(query, evidence)) continue;
                    result.Add(evidence);
                }
            }

            return Task.FromResult<IReadOnlyList<BatchEvidence>>(result);
        }
    }

    public Task<IReadOnlyList<BatchEvidence>> QueryUnversionedLegacyAsync(BatchEvidenceQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BatchEvidence>>([]);
}

public sealed class W1C1EvidenceCommitTests
{
    [Fact]
    public async Task BindingWithoutCoordinator_CommitsObservationThroughAtomicEvidenceCommitter()
    {
        await using var harness = W1C1Harness.Create(rows: 3, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var store = new W1C1EvidenceStateStore(harness.Store, trace);

        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            Trace = trace,
            ExecutionBinding = binding
        });
        var sink = new W1C1Sink(trace);
        var report = await harness.Engine(sink, store).RunTableSyncAsync(harness.Config, harness.Table,
            SyncMode.Full, CancellationToken.None);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(3, report.RowsLoaded);
        Assert.Equal(3, store.Commits.Count);
        foreach (var commit in store.Commits)
        {
            Assert.Equal(binding.Identity, commit.Identity);
            Assert.Equal(binding.ExpectedTarget, commit.ExpectedTarget);
            Assert.Equal(0, commit.ExpectedVersion); // every label is a fresh stream
            Assert.Equal(1, commit.Evidence.Attempt);
            Assert.Equal(BatchEvidenceStage.Verified, commit.Evidence.Stage);
            Assert.Equal(binding.Identity.TargetKey, commit.Evidence.TargetKey);
            Assert.Equal(binding.ExpectedTarget.TargetTable, commit.Evidence.TargetTable);
            Assert.StartsWith($"obs:{commit.Evidence.Label}:1:", commit.IdempotencyKey);
            Assert.Equal(commit.Evidence.Digest, commit.Batch.Digest);
        }

        var state = await store.ReadStateAsync(binding.Stream(store.Commits[0].Evidence.Label), CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(BatchStage.Verified, state.Batch.Stage);
    }

    [Fact]
    public async Task BindingWithoutCoordinator_CommitConflict_StopsRun()
    {
        await using var harness = W1C1Harness.Create(rows: 2, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var store = new W1C1EvidenceStateStore(harness.Store, trace) { ForceConflict = true };

        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            Trace = trace,
            ExecutionBinding = binding
        });
        var sink = new W1C1Sink(trace);
        var report = await harness.Engine(sink, store).RunTableSyncAsync(harness.Config, harness.Table,
            SyncMode.Full, CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("evidence_commit_conflict", report.ErrorMessage);
    }
}