using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1-01 / W1-05-C2 seam: the pipeline executes only what the trusted binding and the recovery coordinator
/// authorise. BeginRunAsync replaces the legacy inline reconcile and DecideAsync is the only path that can
/// authorise a resend (one batch, same label/digest/range).
/// </summary>
public sealed class W1C1CoordinationTests
{
    private sealed class FakeCoordinator : IRecoveryCoordinator
    {
        private readonly object _gate = new();
        private readonly IBatchEvidenceCommitter? _committer;
        private int _evidenceCommits;

        public FakeCoordinator(IBatchEvidenceCommitter? committer = null)
        {
            _committer = committer;
        }

        public List<RecoveryCoordinationRequest> Begins { get; } = [];
        public List<RecoveryCoordinationRequest> Decisions { get; } = [];
        public IReadOnlyList<TransferBatch> KnownBatches { get; set; } = [];
        public int EvidenceCommits => Volatile.Read(ref _evidenceCommits);
        public Func<RecoveryCoordinationRequest, RecoveryCoordinationResult>? OnBegin { get; set; }
        public Func<RecoveryCoordinationRequest, RecoveryCoordinationResult>? OnDecide { get; set; }

        public async Task<RecoveryCoordinationResult> BeginRunAsync(RecoveryCoordinationRequest request, CancellationToken ct)
        {
            lock (_gate) Begins.Add(request);
            var result = OnBegin?.Invoke(request) ?? Result(RecoveryNextAction.None);
            if (_committer is not null && result.Action == RecoveryNextAction.None &&
                result.VerifiedLabels.Count > 0)
                await CommitVerifiedReplaysAsync(request, result.VerifiedLabels, ct).ConfigureAwait(false);
            return result;
        }

        public async Task<RecoveryCoordinationResult> DecideAsync(RecoveryCoordinationRequest request, CancellationToken ct)
        {
            lock (_gate) Decisions.Add(request);
            var result = OnDecide?.Invoke(request) ?? Result(RecoveryNextAction.CommitProgress);
            // Single-writer contract (lead ruling): when the coordinator answers the normal success path
            // it is the one writer that atomically commits the Verified observation to 02-A's
            // IBatchEvidenceCommitter. 05-C2's real RecoveryCoordinationService does this inside
            // DecideAsync; the fake mirrors it so the real SQLite ledger gate can pass.
            if (_committer is not null && result.Action == RecoveryNextAction.CommitProgress &&
                request.Outcome is not null && request.Batch is not null)
                await CommitOutcomeAsync(request, ct).ConfigureAwait(false);
            return result;
        }

        private async Task CommitOutcomeAsync(RecoveryCoordinationRequest request, CancellationToken ct)
        {
            var batch = request.Batch!;
            var outcome = request.Outcome!;
            var receipt = outcome.Receipt;
            var attempt = request.Attempt is > 0 ? request.Attempt.Value : 1;
            var rows = outcome.Rows;
            if (rows is null &&
                (receipt.LoadedRows is not null || receipt.FilteredRows is not null ||
                 receipt.TotalRows is not null || receipt.UnselectedRows is not null))
            {
                rows = new BatchRowCounts
                {
                    LoadedRows = receipt.LoadedRows,
                    FilteredRows = receipt.FilteredRows,
                    TotalRows = receipt.TotalRows,
                    UnselectedRows = receipt.UnselectedRows
                };
            }

            var evidence = Evidence(request.Identity, request.ExpectedTarget, batch, attempt,
                outcome.RemoteStateRaw ?? receipt.Status, outcome.Source, outcome.TransactionId, rows,
                outcome.FirstErrorRef);
            await CommitAsync(request.Identity, request.ExpectedTarget, batch, evidence, attempt,
                request.ObservationId ?? throw new InvalidOperationException("fake_coordinator_missing_observation"),
                ct).ConfigureAwait(false);
        }

        private async Task CommitVerifiedReplaysAsync(RecoveryCoordinationRequest request,
            IReadOnlyList<string> labels, CancellationToken ct)
        {
            foreach (var label in labels)
            {
                var batch = KnownBatches.FirstOrDefault(b =>
                                string.Equals(b.Label, label, StringComparison.Ordinal))
                            ?? throw new InvalidOperationException("fake_coordinator_replay_batch_missing: " + label);
                var receipt = batch.Receipt
                              ?? throw new InvalidOperationException("fake_coordinator_replay_receipt_missing");
                var rows = new BatchRowCounts
                {
                    LoadedRows = receipt.LoadedRows,
                    FilteredRows = receipt.FilteredRows,
                    TotalRows = receipt.TotalRows,
                    UnselectedRows = receipt.UnselectedRows
                };
                var evidence = Evidence(request.Identity, request.ExpectedTarget, batch, 1, receipt.Status,
                    BatchEvidenceSource.PutResponse, null, rows, null);
                await CommitAsync(request.Identity, request.ExpectedTarget, batch, evidence, 1,
                    "begin-run-verified", ct).ConfigureAwait(false);
            }
        }

        private static BatchEvidence Evidence(PipelineIdentity identity, BatchEvidenceTarget target,
            TransferBatch batch, int attempt, string? remoteState, BatchEvidenceSource source,
            string? transactionId, BatchRowCounts? rows, string? firstErrorRef) => new()
        {
            ProjectName = identity.ProjectName,
            PipelineId = identity.PipelineId,
            MappingHash = identity.MappingHash,
            TargetKey = identity.TargetKey,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            Label = batch.Label,
            Digest = batch.Digest,
            Range = new BatchRange
            {
                Split = batch.Split,
                Ordinal = batch.Ordinal,
                ExpectedRows = batch.ExpectedRows,
                SourceRowEnd = batch.SourceRowEnd,
                Through = batch.Through,
                Boundary = batch.Boundary,
                TemporaryPartition = batch.TemporaryPartition
            },
            Attempt = attempt,
            Stage = BatchEvidenceStage.Verified,
            Source = source == BatchEvidenceSource.Unknown ? BatchEvidenceSource.PutResponse : source,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            RemoteState = remoteState,
            TransactionId = transactionId,
            Rows = rows,
            FirstErrorRef = firstErrorRef
        };

        private async Task CommitAsync(PipelineIdentity identity, BatchEvidenceTarget target, TransferBatch batch,
            BatchEvidence evidence, int attempt, string observationId, CancellationToken ct)
        {
            var stream = BatchEvidenceStream.For(identity, batch.Label);
            var state = await _committer!.ReadStateAsync(stream, ct).ConfigureAwait(false);
            var commit = new BatchEvidenceCommit
            {
                Identity = identity,
                Batch = batch with { Stage = BatchStage.Verified },
                Evidence = evidence,
                ExpectedTarget = target,
                ExpectedVersion = state?.Version ?? 0,
                IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                    batch.Label, attempt, observationId)
            };
            var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
            if (invalid is not null) throw new InvalidOperationException("fake_coordinator_commit_invalid: " + invalid);
            var result = await _committer.CommitAsync(commit, ct).ConfigureAwait(false);
            if (result.Outcome is not (BatchEvidenceCommitOutcome.Applied or BatchEvidenceCommitOutcome.Duplicate))
                throw new InvalidOperationException(
                    "fake_coordinator_commit_failed: " + (result.ConflictCode ?? result.Outcome.ToString()));
            Interlocked.Increment(ref _evidenceCommits);
        }

        public static RecoveryCoordinationResult Result(RecoveryNextAction action, string reason = "test") => new()
        {
            Action = action,
            ReasonCode = reason,
            ManualReviewRequired = action == RecoveryNextAction.ManualReview,
            ManualReviewCode = action == RecoveryNextAction.ManualReview ? "test_manual_review" : null
        };
    }

    private static TransferRunOptions Options(TransferRunDiagnostics trace, ExecutionPlanBinding? binding,
        IRecoveryCoordinator? coordinator) => new()
    {
        Trace = trace,
        DrainBudget = TimeSpan.FromSeconds(30),
        ExecutionBinding = binding,
        RecoveryCoordinator = coordinator
    };

    /// <summary>
    /// Only the merged 02-A store implements IBatchEvidenceCommitter. The isolated ws\04 baseline has no
    /// ledger gate, so the evidence-commit assertions are conditional there (the fake coordinator simply
    /// has no committer to write to). The cast goes through object because the baseline SqliteStateStore is
    /// sealed and does not implement the interface (a direct `as` would be a compile error).
    /// </summary>
    private static bool HasCommitter(W1C1Harness harness) =>
        (object)harness.Store is IBatchEvidenceCommitter;

    [Fact]
    public async Task BeginRunAndDecide_UseTheSameSnapshotBinding_CommitProgressIsNormalSuccess()
    {
        await using var harness = W1C1Harness.Create(rows: 5, writeParallelism: 2, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator((object)harness.Store as IBatchEvidenceCommitter);
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(5, report.RowsLoaded);
        if (HasCommitter(harness)) Assert.Equal(5, coordinator.EvidenceCommits);
        Assert.Single(coordinator.Begins);
        var begin = coordinator.Begins[0];
        Assert.Equal(binding.Identity, begin.Identity);
        Assert.Equal(binding.ExpectedTarget, begin.ExpectedTarget);
        Assert.Equal(SyncMode.Full, begin.Mode);
        Assert.Equal(binding.Identity.TargetKey, begin.ExpectedTarget.TargetKey);
        Assert.Equal(5, coordinator.Decisions.Count);
        Assert.All(coordinator.Decisions, decision =>
        {
            Assert.Equal(binding.Identity, decision.Identity);
            Assert.Equal(binding.ExpectedTarget, decision.ExpectedTarget);
            Assert.Equal(begin.RunId, decision.RunId);
            Assert.NotNull(decision.Batch);
            Assert.NotNull(decision.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(decision.ObservationId));
            Assert.Equal(1, decision.Attempt);
        });
        Assert.Equal(5, coordinator.Decisions.Select(d => d.ObservationId).Distinct().Count());
        Assert.Equal(5, sink.Calls.Count);
        Assert.All(sink.Calls, pair => Assert.Equal(1, pair.Value));
    }

    [Fact]
    public async Task CoordinatorSendOriginal_IsTheOnlyAuthorisedResend_SameLabelDigestAndNextAttempt()
    {
        await using var harness = W1C1Harness.Create(rows: 2, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator((object)harness.Store as IBatchEvidenceCommitter);
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);
        var first = 0;
        sink.Handler = (ordinal, payload, label, ct) =>
        {
            if (ordinal == 0 && Interlocked.Exchange(ref first, 1) == 0)
                return Task.FromResult(new StreamLoadResult(label, "Fail", 0, 0, payload.Length, "rejected"));
            return Task.FromResult(W1C1Sink.Ok(label, payload.Length));
        };
        coordinator.OnDecide = request =>
            request.Batch!.Ordinal == 0 && request.Attempt == 1
                ? FakeCoordinator.Result(RecoveryNextAction.SendOriginal, "resend_once")
                : FakeCoordinator.Result(RecoveryNextAction.CommitProgress);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(2, report.RowsLoaded);
        Assert.Equal(2, sink.Calls[0]);
        Assert.Equal(1, sink.Calls[1]);
        Assert.Equal(3, report.BatchesSent); // two attempts for ordinal 0 plus one for ordinal 1
        if (HasCommitter(harness)) Assert.Equal(2, coordinator.EvidenceCommits);

        var forZero = coordinator.Decisions.Where(d => d.Batch!.Ordinal == 0).ToList();
        Assert.Equal(new[] { 1, 2 }, forZero.Select(d => d.Attempt ?? 0).ToArray());
        Assert.Equal(forZero[0].Batch!.Label, forZero[1].Batch!.Label);
        Assert.Equal(forZero[0].Batch!.Digest, forZero[1].Batch!.Digest);
        Assert.NotEqual(forZero[0].ObservationId, forZero[1].ObservationId);
        Assert.All(forZero, d => Assert.Equal(binding.Identity, d.Identity));
    }

    [Fact]
    public async Task SendOriginalWithResendProhibition_IsNotExecuted()
    {
        await using var harness = W1C1Harness.Create(rows: 2, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator
        {
            OnDecide = request => request.Batch!.Ordinal == 0
                ? new RecoveryCoordinationResult
                {
                    Action = RecoveryNextAction.SendOriginal,
                    ReasonCode = "resend_should_be_blocked",
                    Prohibitions = RecoveryProhibition.Resend
                }
                : FakeCoordinator.Result(RecoveryNextAction.CommitProgress)
        };
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);
        sink.Handler = (ordinal, payload, label, ct) => ordinal == 0
            ? Task.FromResult(new StreamLoadResult(label, "Fail", 0, 0, payload.Length, "rejected"))
            : Task.FromResult(W1C1Sink.Ok(label, payload.Length));

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("recovery_prohibited", report.ErrorMessage);
        Assert.Equal(1, sink.Calls[0]);
    }

    [Fact]
    public async Task SendOriginalWithManualReviewRequired_IsNotExecuted()
    {
        await using var harness = W1C1Harness.Create(rows: 2, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator
        {
            OnDecide = request => request.Batch!.Ordinal == 0
                ? new RecoveryCoordinationResult
                {
                    Action = RecoveryNextAction.SendOriginal,
                    ReasonCode = "needs_eyes",
                    ManualReviewRequired = true,
                    ManualReviewCode = "operator_review"
                }
                : FakeCoordinator.Result(RecoveryNextAction.CommitProgress)
        };
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("manual_review_required", report.ErrorMessage);
        Assert.Equal(1, sink.Calls[0]);
    }

    [Fact]
    public async Task SendOriginalWithBoundDecisionForAnotherStream_IsRejected()
    {
        await using var harness = W1C1Harness.Create(rows: 2, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator
        {
            OnDecide = request => request.Batch!.Ordinal == 0
                ? new RecoveryCoordinationResult
                {
                    Action = RecoveryNextAction.SendOriginal,
                    ReasonCode = "stale_binding",
                    EvidenceVersion = 1,
                    BoundDecision = new BoundRecoveryDecision
                    {
                        Stream = BatchEvidenceStream.For(binding.Identity, "different_label"),
                        EvidenceVersion = 1,
                        Decision = new RecoveryDecision
                        {
                            NextAction = RecoveryNextAction.SendOriginal,
                            ReasonCode = "stale_binding",
                            EvidenceVersion = 1
                        }
                    }
                }
                : FakeCoordinator.Result(RecoveryNextAction.CommitProgress)
        };
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("recovery_decision_mismatch", report.ErrorMessage);
        Assert.Equal(1, sink.Calls[0]);
    }

    [Fact]
    public async Task CoordinatorManualReview_StopsRun_WithoutResend()
    {
        await using var harness = W1C1Harness.Create(rows: 3, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator
        {
            OnDecide = request => request.Batch!.Ordinal == 0
                ? FakeCoordinator.Result(RecoveryNextAction.ManualReview, "needs_eyes")
                : FakeCoordinator.Result(RecoveryNextAction.CommitProgress)
        };
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("manual_review_required", report.ErrorMessage);
        Assert.Equal(1, sink.Calls[0]);
        Assert.DoesNotContain(1, sink.Calls.Keys);
    }

    [Fact]
    public async Task BeginRunNonNoneAction_StopsBeforeAnyDispatch()
    {
        await using var harness = W1C1Harness.Create(rows: 3, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator
        {
            OnBegin = _ => FakeCoordinator.Result(RecoveryNextAction.ManualReview, "blocked")
        };
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("manual_review_required", report.ErrorMessage);
        Assert.Empty(sink.Calls);
        Assert.Empty(coordinator.Decisions);
    }

    [Fact]
    public async Task CoordinatorWithoutSnapshotBinding_IsRejectedBeforeAnySend()
    {
        await using var harness = W1C1Harness.Create(rows: 3, writeParallelism: 1, parallelism: 1);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator();
        using var scope = TransferRunOptions.Use(Options(trace, null, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("execution_snapshot_required", report.ErrorMessage);
        Assert.Empty(sink.Calls);
        Assert.Empty(coordinator.Begins);
    }

    [Fact]
    public async Task SnapshotBindingFromAnotherProject_IsRejectedBeforeAnySend()
    {
        await using var harness = W1C1Harness.Create(rows: 3, writeParallelism: 1, parallelism: 1);
        var foreign = ExecutionSnapshot.Create(harness.Config with { ProjectName = "another-proj" });
        var binding = foreign.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator();
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("execution_binding_identity_mismatch", report.ErrorMessage);
        Assert.Empty(sink.Calls);
        Assert.Empty(coordinator.Begins);
    }

    [Fact]
    public async Task BeginRunVerifiedLabels_SkipsPersistedBatchesWithoutResending()
    {
        await using var harness = W1C1Harness.Create(rows: 5, writeParallelism: 1, parallelism: 1);

        // First run (legacy path) verifies batches 0..2 then fails at 3, leaving verified open batches.
        var trace1 = new TransferRunDiagnostics();
        using (TransferRunOptions.Use(new TransferRunOptions { Trace = trace1 }))
        {
            var sink1 = new W1C1Sink(trace1);
            // A terminal Failed receipt (journal stage Failed = closed) leaves no unresolved Dispatched batch
            // behind: only the three Verified open batches remain for the second (coordinated) run to replay.
            sink1.Handler = (ordinal, payload, label, ct) => ordinal == 3
                ? Task.FromResult(new StreamLoadResult(label, "Fail", 0, 0, payload.Length, "rejected"))
                : Task.FromResult(W1C1Sink.Ok(label, payload.Length));
            var failed = await harness.Engine(sink1).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
                CancellationToken.None);
            Assert.False(failed.Succeeded);
        }

        var open = await harness.Store.GetOpenBatchesAsync(harness.Identity, CancellationToken.None);
        var verifiedLabels = open.Where(b => b.Stage == BatchStage.Verified).Select(b => b.Label).ToList();
        Assert.Equal(3, verifiedLabels.Count);

        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace2 = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator((object)harness.Store as IBatchEvidenceCommitter)
        {
            KnownBatches = open,
            OnBegin = _ => new RecoveryCoordinationResult
            {
                Action = RecoveryNextAction.None,
                ReasonCode = "already_verified",
                VerifiedLabels = verifiedLabels
            }
        };
        using var scope = TransferRunOptions.Use(Options(trace2, binding, coordinator));
        var sink2 = new W1C1Sink(trace2);

        var report = await harness.Engine(sink2).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(5, report.RowsRead);
        Assert.Equal(5, report.RowsLoaded);
        Assert.Equal(new[] { 3, 4 }, sink2.Calls.Keys.OrderBy(k => k).ToArray());
        Assert.All(sink2.Calls, pair => Assert.Equal(1, pair.Value));
        Assert.Equal(2, coordinator.Decisions.Count);
        if (HasCommitter(harness)) Assert.Equal(5, coordinator.EvidenceCommits);
    }

    [Fact]
    public async Task RealDorisBatchTargetEvidenceAwarePath_IsUsedWhenAvailable_AndOutcomeReachesCoordinator()
    {
        var targetType = typeof(SyncEngineService).Assembly.GetType("LetheWake.Core.Plugins.DorisBatchTarget");
        if (targetType is null || !typeof(IEvidenceAwareBatchSink).IsAssignableFrom(targetType))
        {
            // Isolated ws\04 baseline before the 03-B merge: DorisBatchTarget is not evidence-aware yet.
            return;
        }

        await using var harness = W1C1Harness.Create(rows: 3, writeParallelism: 1, parallelism: 1);
        var snapshot = ExecutionSnapshot.Create(harness.Config);
        var binding = snapshot.Bind(harness.Table.Name);
        var trace = new TransferRunDiagnostics();
        var coordinator = new FakeCoordinator((object)harness.Store as IBatchEvidenceCommitter);
        using var scope = TransferRunOptions.Use(Options(trace, binding, coordinator));
        var sink = new W1C1Sink(trace);

        var report = await harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);

        Assert.True(report.Succeeded, report.ErrorMessage);
        // The real DorisBatchTarget implements IEvidenceAwareBatchSink after the 03-B merge: the pipeline
        // must take SendWithEvidenceAsync for every batch and hand the rich outcome to DecideAsync.
        Assert.Equal(3, trace.EvidenceAwareSends);
        Assert.Equal(3, coordinator.Decisions.Count);
        Assert.All(coordinator.Decisions, decision =>
        {
            var outcome = Assert.IsType<BatchTransportOutcome>(decision.Outcome);
            Assert.Equal(BatchEvidenceSource.PutResponse, outcome.Source);
            Assert.Equal("Success", outcome.RemoteStateRaw);
            Assert.True(outcome.CountsVerified);
            Assert.NotNull(outcome.Rows);
            Assert.Equal(1L, outcome.Rows!.LoadedRows);
        });
    }
}