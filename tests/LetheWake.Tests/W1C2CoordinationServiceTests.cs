using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Exercises the frozen 01-I <see cref="IRecoveryCoordinator"/> seam exactly as 04-C1 calls it:
/// BeginRunAsync before dispatch and DecideAsync after a transport outcome or before a retry.
/// </summary>
public sealed class W1C2CoordinationServiceTests
{
    private static ExecutionPlanBinding Plan()
    {
        var path = Path.Combine(Path.GetTempPath(), $"w1c2-coord-{Guid.NewGuid():N}.db");
        var config = SyncEngineServiceTests.CreateConfig(path);
        var snapshot = ExecutionSnapshot.Create(config);
        return snapshot.Bind(config.Tables.Single().Name);
    }

    private static TransferBatch Batch(string label, long expectedRows = 50_000,
        BatchStage stage = BatchStage.Dispatched) =>
        new(label, "run-w1c2", SyncMode.Full, "split-A", 0, W1C2Fixtures.Digest, expectedRows, null, null, stage);

    private static RecoveryCoordinationRequest Request(
        ExecutionPlanBinding binding,
        TransferBatch? batch = null,
        BatchTransportOutcome? outcome = null,
        string? observationId = null,
        int? attempt = null) => new()
    {
        Identity = binding.Identity,
        ExpectedTarget = binding.ExpectedTarget,
        Mode = SyncMode.Full,
        RunId = "run-w1c2",
        Binding = null,
        Batch = batch,
        Outcome = outcome,
        ObservationId = observationId,
        Attempt = attempt
    };

    private static BatchEvidence Evidence(
        ExecutionPlanBinding binding,
        TransferBatch batch,
        int attempt = 1,
        BatchEvidenceStage stage = BatchEvidenceStage.Observed,
        string? remote = null,
        BatchRowCounts? rows = null,
        BatchEvidenceSource source = BatchEvidenceSource.LoadStateQuery,
        string? transactionId = null)
    {
        var target = binding.ExpectedTarget;
        return new BatchEvidence
        {
            ProjectName = binding.Identity.ProjectName,
            PipelineId = binding.Identity.PipelineId,
            MappingHash = binding.Identity.MappingHash,
            TargetKey = binding.Identity.TargetKey,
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
            Stage = stage,
            Source = source,
            ObservedAtUtc = W1C2Fixtures.T0,
            RemoteState = remote,
            TransactionId = transactionId,
            Rows = rows
        };
    }

    private static async Task<BatchEvidenceCommitResult> SeedAsync(
        W1C2CoordinationStore store, ExecutionPlanBinding binding, TransferBatch batch, BatchEvidence evidence,
        long expectedVersion = 0, string observationId = "seed")
    {
        var commit = new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = batch with
            {
                Stage = evidence.Stage == BatchEvidenceStage.Verified ? BatchStage.Verified : batch.Stage
            },
            Evidence = evidence,
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                batch.Label, evidence.Attempt, observationId)
        };
        return await store.CommitAsync(commit, default);
    }

    private static BatchTransportOutcome Outcome(
        TransferBatch batch, string? remote = "VISIBLE", BatchRowCounts? rows = null, string? transactionId = "tx-1",
        bool ambiguous = false, BatchEvidenceSource source = BatchEvidenceSource.LoadStateQuery) => new()
    {
        Receipt = new StreamLoadResult(batch.Label, remote ?? "UNKNOWN", rows?.LoadedRows, rows?.FilteredRows, 10, null),
        RemoteStateRaw = remote,
        Rows = rows,
        TransactionId = transactionId,
        Source = source,
        IsAmbiguous = ambiguous
    };

    [Fact]
    public async Task BeginRun_FreshRun_ReturnsNone_NoWrites()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        var result = await service.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.None, result.Action);
        Assert.Equal("no_open_batches", result.ReasonCode);
        Assert.Empty(result.VerifiedLabels);
        Assert.Empty(store.Evidence.Snapshot());
    }

    [Fact]
    public async Task BeginRun_FirstUnknownDoesNotBlockLaterVerification_AndVerifiedLabelsAreReturned()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var unknownBatch = Batch("lw_unknown");
        var verifiedBatch = Batch("lw_verified");
        store.OpenBatches.AddRange([unknownBatch, verifiedBatch]);
        await SeedAsync(store, binding, unknownBatch, Evidence(binding, unknownBatch, remote: "UNKNOWN"), 0, "s1");
        await SeedAsync(store, binding, verifiedBatch,
            Evidence(binding, verifiedBatch, stage: BatchEvidenceStage.Verified, remote: "VISIBLE",
                rows: W1C2Fixtures.VerifiedCounts()), 0, "s2");

        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));
        var result = await service.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.Recheck, result.Action);
        Assert.Equal("load_pending", result.ReasonCode);
        Assert.Equal("lw_unknown", result.BoundDecision!.Stream.Label);
        Assert.Equal(1, result.EvidenceVersion);
        Assert.Contains("lw_verified", result.VerifiedLabels);
        Assert.DoesNotContain("lw_unknown", result.VerifiedLabels);
        Assert.True((result.Prohibitions & RecoveryWatermarkSafety.ProgressProhibitions) ==
            RecoveryWatermarkSafety.ProgressProhibitions);
        Assert.True((result.Prohibitions & RecoveryProhibition.Resend) != 0);
    }

    [Fact]
    public async Task BeginRun_AllOpenBatchesVerified_ReturnsNoneWithVerifiedLabels()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_done");
        store.OpenBatches.Add(batch);
        await SeedAsync(store, binding, batch,
            Evidence(binding, batch, stage: BatchEvidenceStage.Verified, remote: "VISIBLE",
                rows: W1C2Fixtures.VerifiedCounts()), 0, "s1");

        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));
        var result = await service.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.None, result.Action);
        Assert.Equal("all_open_batches_verified", result.ReasonCode);
        Assert.Equal(["lw_done"], result.VerifiedLabels);
    }

    [Fact]
    public async Task BeginRun_OldMappingWork_IsManualReview_AndLastAuditLocatesTheOldBatch()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        store.OpenWork.Add(new OpenWork(binding.Identity.ProjectName, binding.Identity.PipelineId,
            "mapping-old", binding.TargetKey, "lw_old_label", "Batch", "Dispatched", null));

        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));
        var result = await service.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.ManualReview, result.Action);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, result.ReasonCode);
        Assert.True(result.ManualReviewRequired);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, result.ManualReviewCode);
        Assert.True((result.Prohibitions & RecoveryProhibition.AdvanceWatermark) != 0);
        Assert.True((result.Prohibitions & RecoveryProhibition.Resend) != 0);
        Assert.NotNull(service.LastAudit);
        Assert.Equal("lw_old_label", Assert.Single(service.LastAudit!.OldWork).Label);
        Assert.Equal("mapping-old", service.LastAudit.OldWork[0].MappingHash);
        Assert.Empty(store.Evidence.Snapshot());
    }

    [Fact]
    public async Task BeginRun_ClosedHistoricalEvidenceOrLegacyCheckpoint_IsNotOpenWork()
    {
        // A table may legitimately switch mapping (e.g. UpdateTime -> ordered MLOG). Closed history
        // and a legacy checkpoint are judged by the existing initialization / legacy-attestation
        // gates, not by BeginRun's old-open-work audit.
        var binding = Plan();

        var oldStore = new W1C2CoordinationStore();
        var oldBatch = Batch("lw_old_evidence");
        await oldStore.AppendAsync(
            Evidence(binding, oldBatch, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts()) with
            {
                MappingHash = "mapping-old"
            }, default);
        var evidenceService = new RecoveryCoordinationService(oldStore, binding,
            new W1C2ManualClock(W1C2Fixtures.T0));
        var fromEvidence = await evidenceService.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.None, fromEvidence.Action);
        Assert.Equal("no_open_batches", fromEvidence.ReasonCode);
        Assert.Null(await oldStore.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, oldBatch.Label), default));

        var checkpointStore = new W1C2CoordinationStore();
        checkpointStore.Checkpoints.Add(new CheckpointReference(binding.Identity.TableName,
            binding.Identity.PipelineId, null));
        var checkpointService = new RecoveryCoordinationService(checkpointStore, binding,
            new W1C2ManualClock(W1C2Fixtures.T0));
        var fromCheckpoint = await checkpointService.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.None, fromCheckpoint.Action);
        Assert.Equal("no_open_batches", fromCheckpoint.ReasonCode);

        // No old work at all (empty inventory + no batches) is a clean first write.
        var freshStore = new W1C2CoordinationStore();
        var clean = await new RecoveryCoordinationService(freshStore, binding,
            new W1C2ManualClock(W1C2Fixtures.T0)).BeginRunAsync(Request(binding), default);
        Assert.Equal(RecoveryNextAction.None, clean.Action);
    }

    [Fact]
    public async Task BeginRun_MismatchedRequestBinding_IsRejectedWithoutReadingOrWriting()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        var wrongIdentity = Request(binding) with
        {
            Identity = binding.Identity with { MappingHash = "other-mapping" }
        };
        var wrongIdentityResult = await service.BeginRunAsync(wrongIdentity, default);
        Assert.Equal(RecoveryNextAction.ManualReview, wrongIdentityResult.Action);
        Assert.Equal("recovery_binding_mismatch", wrongIdentityResult.ReasonCode);

        var wrongTarget = Request(binding) with
        {
            ExpectedTarget = binding.ExpectedTarget with { TargetTable = "other_table" }
        };
        var wrongTargetResult = await service.BeginRunAsync(wrongTarget, default);
        Assert.Equal(RecoveryNextAction.ManualReview, wrongTargetResult.Action);
        Assert.Equal("recovery_target_mismatch", wrongTargetResult.ReasonCode);
        Assert.Empty(store.Evidence.Snapshot());
    }

    [Fact]
    public async Task BeginRun_RetryEligibleBatch_DoesNotReturnSendOriginal_ButDecideDoes()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_aborted");
        store.OpenBatches.Add(batch);
        await SeedAsync(store, binding, batch, Evidence(binding, batch, remote: "ABORTED"), 0, "s1");

        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));
        var begin = await service.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.Recheck, begin.Action);
        Assert.Equal("recovery_retry_requires_batch_decision", begin.ReasonCode);
        Assert.Null(begin.BoundDecision);
        Assert.True((begin.Prohibitions & RecoveryProhibition.Resend) != 0);

        var decide = await service.DecideAsync(Request(binding, batch: batch), default);
        Assert.Equal(RecoveryNextAction.SendOriginal, decide.Action);
        Assert.Equal("aborted_retry_authorized", decide.ReasonCode);
        Assert.NotNull(decide.BoundDecision);
        Assert.Equal(batch.Label, decide.BoundDecision!.Stream.Label);
        Assert.Equal(1, decide.EvidenceVersion);
        Assert.True((decide.Prohibitions & RecoveryProhibition.Resend) == 0);
        Assert.True((decide.Prohibitions & RecoveryWatermarkSafety.ProgressProhibitions) ==
            RecoveryWatermarkSafety.ProgressProhibitions);
    }

    [Fact]
    public async Task Decide_FirstSuccessfulOutcome_RegistersEvidenceAndReturnsCommitProgress()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_ok");
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));
        var outcome = Outcome(batch, "VISIBLE", W1C2Fixtures.VerifiedCounts(), "tx-1");

        var result = await service.DecideAsync(Request(binding, batch, outcome, "obs-1", 1), default);

        Assert.Equal(RecoveryNextAction.CommitProgress, result.Action);
        Assert.Equal("batch_verified", result.ReasonCode);
        Assert.Equal(1, result.EvidenceVersion);
        Assert.NotNull(result.BoundDecision);
        Assert.Equal(batch.Label, result.BoundDecision!.Stream.Label);
        Assert.Contains(batch.Label, result.VerifiedLabels);
        Assert.False(result.ManualReviewRequired);

        var state = await store.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, batch.Label), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(BatchEvidenceStage.Observed, state.Evidence.Stage); // raw observation is always Observed
        Assert.Equal("VISIBLE", state.Evidence.RemoteState);
        Assert.Single(store.Evidence.Snapshot());
    }

    [Fact]
    public async Task Decide_ReplayedOutcome_IsIdempotent_EvenWhenTheClockMoved()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_replay");
        var clock = new W1C2ManualClock(W1C2Fixtures.T0);
        var service = new RecoveryCoordinationService(store, binding, clock);
        var outcome = Outcome(batch, "VISIBLE", W1C2Fixtures.VerifiedCounts(), "tx-1");
        var request = Request(binding, batch, outcome, "obs-1", 1);

        var first = await service.DecideAsync(request, default);
        Assert.Equal(RecoveryNextAction.CommitProgress, first.Action);

        clock.Now = W1C2Fixtures.T0.AddMinutes(5);
        var second = await service.DecideAsync(request, default);

        Assert.Equal(RecoveryNextAction.CommitProgress, second.Action);
        Assert.Equal(first.EvidenceVersion, second.EvidenceVersion);
        Assert.Equal(first.BoundDecision, second.BoundDecision);
        Assert.Equal(1, (await store.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, batch.Label), default))!.Version);
        Assert.Single(store.Evidence.Snapshot());
    }

    [Fact]
    public async Task Decide_AbortedOutcome_AuthorizesSendOriginal_WithinAttemptBudget_ThenStops()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_retry");
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        var attempt1 = await service.DecideAsync(
            Request(binding, batch, Outcome(batch, "ABORTED", transactionId: null), "obs-a1", 1), default);
        Assert.Equal(RecoveryNextAction.SendOriginal, attempt1.Action);
        Assert.Equal("aborted_retry_authorized", attempt1.ReasonCode);
        Assert.Equal(1, attempt1.EvidenceVersion);

        var attempt2 = await service.DecideAsync(
            Request(binding, batch, Outcome(batch, "ABORTED", transactionId: null), "obs-a2", 2), default);
        Assert.Equal(RecoveryNextAction.SendOriginal, attempt2.Action);
        Assert.Equal(2, attempt2.EvidenceVersion);

        var attempt3 = await service.DecideAsync(
            Request(binding, batch, Outcome(batch, "ABORTED", transactionId: null), "obs-a3", 3), default);
        Assert.Equal(RecoveryNextAction.ManualReview, attempt3.Action);
        Assert.True(attempt3.ManualReviewRequired);
        Assert.Equal("retry_budget_exhausted", attempt3.ReasonCode);
        Assert.Equal("retry_budget_exhausted", attempt3.ManualReviewCode);
        Assert.True((attempt3.Prohibitions & RecoveryProhibition.Resend) != 0);

        var state = await store.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, batch.Label), default);
        Assert.Equal(3, state!.Version);
        Assert.Equal(3, state.Evidence.Attempt); // attempts preserved on the same stream/label
    }

    [Fact]
    public async Task Decide_AmbiguousOutcome_NeverAuthorizesResend()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_ambiguous");
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        var result = await service.DecideAsync(
            Request(binding, batch, Outcome(batch, "ABORTED", transactionId: null, ambiguous: true), "obs-amb", 1),
            default);

        Assert.NotEqual(RecoveryNextAction.SendOriginal, result.Action);
        Assert.Equal(RecoveryNextAction.ManualReview, result.Action);
        Assert.Equal("resend_prohibited", result.ReasonCode);
        Assert.True(result.ManualReviewRequired);
        Assert.True((result.Prohibitions & RecoveryProhibition.Resend) != 0);
    }

    [Fact]
    public async Task Decide_NoOutcome_ReAdjudicatesThePersistedBatch_AndNeedsNoObservationId()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_recheck");
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        var first = await service.DecideAsync(
            Request(binding, batch, Outcome(batch, "UNKNOWN", transactionId: null), "obs-u1", 1), default);
        Assert.Equal(RecoveryNextAction.Recheck, first.Action);
        Assert.Equal("load_pending", first.ReasonCode);

        var again = await service.DecideAsync(Request(binding, batch: batch), default);
        Assert.Equal(RecoveryNextAction.Recheck, again.Action);
        Assert.Equal(first.EvidenceVersion, again.EvidenceVersion);
        Assert.NotNull(again.BoundDecision);
        Assert.Equal(batch.Label, again.BoundDecision!.Stream.Label);
        Assert.True(again.RecheckAfterUtc > W1C2Fixtures.T0);
    }

    [Fact]
    public async Task Decide_OutcomeWithoutObservationId_IsRejected_WithZeroWrites()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batch = Batch("lw_no_obs");
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        var result = await service.DecideAsync(
            Request(binding, batch, Outcome(batch, "VISIBLE", W1C2Fixtures.VerifiedCounts()), null, 1), default);

        Assert.Equal(RecoveryNextAction.ManualReview, result.Action);
        Assert.Equal("recovery_observation_id_required", result.ReasonCode);
        Assert.Empty(store.Evidence.Snapshot());
        Assert.Null(await store.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, batch.Label), default));
    }

    [Fact]
    public async Task Decide_VictimOfAnotherBatch_DoesNotAuthorizeTheRequestedBatch()
    {
        var binding = Plan();
        var store = new W1C2CoordinationStore();
        var batchA = Batch("lw_a");
        var batchB = Batch("lw_b");
        var service = new RecoveryCoordinationService(store, binding, new W1C2ManualClock(W1C2Fixtures.T0));

        // Only A is aborted (retry eligible); B is unknown.
        await SeedAsync(store, binding, batchA, Evidence(binding, batchA, remote: "ABORTED"), 0, "a1");
        await SeedAsync(store, binding, batchB, Evidence(binding, batchB, remote: "UNKNOWN"), 0, "b1");

        var decisionForB = await service.DecideAsync(Request(binding, batch: batchB), default);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, decisionForB.Action);
        Assert.Equal(RecoveryNextAction.Recheck, decisionForB.Action);
        Assert.Equal(batchB.Label, decisionForB.BoundDecision!.Stream.Label);

        var decisionForA = await service.DecideAsync(Request(binding, batch: batchA), default);
        Assert.Equal(RecoveryNextAction.SendOriginal, decisionForA.Action);
        Assert.Equal(batchA.Label, decisionForA.BoundDecision!.Stream.Label);
    }
}

/// <summary>In-memory store exposing the W1 optional capabilities over the W0 committer double.</summary>
internal sealed class W1C2CoordinationStore : IRecoveryStore, IBatchEvidenceCommitter, IBatchEvidenceStore, IRecoveryInventory
{
    public InMemoryBatchEvidenceCommitter Evidence { get; } = new();
    public List<TransferBatch> OpenBatches { get; } = [];
    public List<OpenWork> OpenWork { get; } = [];
    public List<CheckpointReference> Checkpoints { get; } = [];
    public bool Incompatible { get; set; }

    public Task<BatchEvidenceCommitResult> CommitAsync(BatchEvidenceCommit commit, CancellationToken ct) =>
        Evidence.CommitAsync(commit, ct);

    public Task<BatchEvidenceCommittedState?> ReadStateAsync(BatchEvidenceStream stream, CancellationToken ct) =>
        Evidence.ReadStateAsync(stream, ct);

    public Task<IReadOnlyList<BatchEvidence>> QueryAsync(BatchEvidenceQuery query, CancellationToken ct) =>
        Evidence.QueryAsync(query, ct);

    public Task<IReadOnlyList<BatchEvidence>> QueryUnversionedLegacyAsync(BatchEvidenceQuery query, CancellationToken ct) =>
        Evidence.QueryUnversionedLegacyAsync(query, ct);

    public Task AppendAsync(BatchEvidence evidence, CancellationToken ct) => Evidence.AppendAsync(evidence, ct);

    public Task<IReadOnlyList<BatchEvidence>> ListByLabelAsync(string projectName, string pipelineId, string label,
        CancellationToken ct) => Evidence.ListByLabelAsync(projectName, pipelineId, label, ct);

    public Task<IReadOnlyList<BatchEvidence>> ListByPipelineAsync(string projectName, string pipelineId,
        CancellationToken ct) => Evidence.ListByPipelineAsync(projectName, pipelineId, ct);

    public Task<IReadOnlyList<OpenWork>> ListOpenWorkAsync(string projectName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OpenWork>>(OpenWork);

    public Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct) =>
        Task.FromResult(Incompatible);

    public Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TransferBatch>>(OpenBatches);

    public Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CheckpointReference>>(Checkpoints);

    public Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy,
        CancellationToken ct) => throw new NotSupportedException();

    public Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct) =>
        throw new NotSupportedException();
}