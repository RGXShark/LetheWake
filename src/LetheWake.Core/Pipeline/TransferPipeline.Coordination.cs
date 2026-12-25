using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Pipeline;

/// <summary>
/// W1-01 / W1-05-C2 seams. C1 is only the transport executor: the trusted plan binding comes from one
/// <see cref="ExecutionSnapshot"/> and every recovery/retry action is authorised by the 05-C2 coordinator.
/// </summary>
internal sealed partial class TransferPipeline
{
    // A safety ceiling on coordinator-authorised resends; the real retry budget belongs to 05-C2.
    private const int MaxCoordinatedAttempts = 16;

    private void VerifyExecutionBinding(ExecutionPlanBinding planBinding)
    {
        if (planBinding.Identity != identity)
            throw new InvalidOperationException("execution_binding_identity_mismatch");
        if (!string.Equals(planBinding.TableName, identity.TableName, StringComparison.Ordinal))
            throw new InvalidOperationException("execution_binding_table_mismatch");
        _ = planBinding.Snapshot; // throws execution_binding_detached when the binding has no snapshot
        if (!BatchEvidenceCommitRules.IsExpectedTargetValid(planBinding.ExpectedTarget))
            throw new InvalidOperationException("execution_binding_target_invalid");
    }

    private static void ValidateCoordinationResult(RecoveryCoordinationResult result)
    {
        if (result.FormatVersion != 1 || !Enum.IsDefined(result.Action) || string.IsNullOrWhiteSpace(result.ReasonCode))
            throw new InvalidOperationException("recovery_coordination_result_invalid");
    }

    private static InvalidOperationException CoordinationStopped(RecoveryCoordinationResult result)
    {
        var code = result.Action == RecoveryNextAction.ManualReview || result.ManualReviewRequired
            ? "manual_review_required"
            : "recovery_required";
        var detail = result.ManualReviewCode ?? result.ReasonCode;
        return new InvalidOperationException($"{code}: {result.Action}, {detail}");
    }

    /// <summary>
    /// A SendOriginal answer is not self-executing: a manual-review requirement, an explicit resend prohibition
    /// (or unknown prohibition bit), or a producer-frozen BoundDecision for another stream turns it into a stop.
    /// C1 never re-binds a decision and never decides a retry itself.
    /// </summary>
    private static void ValidateSendOriginalDecision(RecoveryCoordinationResult result,
        ExecutionPlanBinding planBinding, TransferBatch batch)
    {
        if (result.ManualReviewRequired)
            throw new InvalidOperationException(
                $"manual_review_required: {result.ManualReviewCode ?? result.ReasonCode}");
        if (RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.SendOriginal, result.Prohibitions))
            throw new InvalidOperationException($"recovery_prohibited: {result.ReasonCode}");
        if (result.BoundDecision is not { } bound) return;
        var expectedStream = planBinding.Stream(batch.Label);
        if (bound.FormatVersion != 1 || bound.Decision.FormatVersion != 1 ||
            !RecoveryDecisionBindingRules.IsStreamValid(bound.Stream) ||
            bound.Stream != expectedStream ||
            bound.EvidenceVersion <= 0 ||
            bound.Decision.EvidenceVersion != bound.EvidenceVersion ||
            bound.Decision.NextAction != RecoveryNextAction.SendOriginal ||
            bound.Decision.ManualReviewRequired ||
            RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.SendOriginal,
                bound.Decision.Prohibitions) ||
            result.EvidenceVersion is { } version && version != bound.EvidenceVersion)
            throw new InvalidOperationException("recovery_decision_mismatch");
    }

    /// <summary>
    /// A coordinator-authorised replay list only names persisted labels that are already verified. C1 resolves
    /// them against the journal and still re-checks the immutable range/digest/boundary invariants before using
    /// one to skip a re-send. It never derives an action from the list.
    /// </summary>
    private async Task ApplyVerifiedLabelsAsync(IReadOnlyList<string> labels, SyncMode mode, SyncWatermark? boundary,
        TransferStatistics stats, CancellationToken ct)
    {
        if (labels.Count == 0) return;
        var open = await journal.GetOpenBatchesAsync(identity, ct);
        var byLabel = new Dictionary<string, TransferBatch>(StringComparer.Ordinal);
        foreach (var item in open) byLabel[item.Label] = item;

        foreach (var label in labels)
        {
            if (string.IsNullOrWhiteSpace(label) || !byLabel.TryGetValue(label, out var batch))
                throw new InvalidOperationException($"recovery_verified_label_missing: {label}");
            if (batch.FormatVersion != 1 || !Enum.IsDefined(batch.Stage) || batch.Evidence is { FormatVersion: not 1 })
                throw new InvalidOperationException("recovery_format_unsupported");
            if (batch.Binding != binding || batch.LayoutHash is { } layout && layout != _layout ||
                batch.Through != through)
                throw new InvalidOperationException("recovery_binding_mismatch");
            if (batch.Mode != mode) throw new InvalidOperationException($"recovery_mode_required: {batch.Mode}");
            if (batch.Stage != BatchStage.Verified || batch.Receipt is null || !Valid(batch, batch.Receipt, table))
                throw new InvalidOperationException("recovery_receipt_invalid");
            if (boundary?.LastUpdateTime != batch.Boundary?.LastUpdateTime ||
                boundary?.LastSequence != batch.Boundary?.LastSequence ||
                boundary?.Position != batch.Boundary?.Position)
                throw new InvalidOperationException("recovery_boundary_changed");
            stats.HasPriorWrites = true;
            if (!_verified.TryAdd((batch.Split, batch.Ordinal), batch))
                throw new InvalidOperationException("duplicate_recovery_position");
        }
    }

    /// <summary>
    /// Adapts the legacy receipt shape into a <see cref="BatchTransportOutcome"/> when the target is not
    /// evidence-aware. All fields are observations only; no recovery decision is derived here.
    /// </summary>
    private BatchTransportOutcome LegacyOutcome(TransferBatch batch, StreamLoadResult receipt) => new()
    {
        Receipt = receipt,
        RemoteStateRaw = receipt.Status,
        Rows = new BatchRowCounts
        {
            LoadedRows = receipt.LoadedRows,
            FilteredRows = receipt.FilteredRows,
            TotalRows = receipt.TotalRows,
            UnselectedRows = receipt.UnselectedRows
        },
        Source = BatchEvidenceSource.PutResponse,
        IsAmbiguous = receipt.State is LoadState.Pending or LoadState.Committed,
        RequestRejected = receipt.State == LoadState.Failed,
        CountsVerified = Valid(batch, receipt, table),
        FormatVersion = 1
    };

    /// <summary>
    /// Submit one transport observation to 02-A's atomic committer using the binding-derived identity, expected
    /// target and stream. Refuses to guess a version: the current state is re-read for every commit and a
    /// conflict/unavailable outcome stops the run rather than being treated as success.
    /// </summary>
    private async Task CommitObservationAsync(IBatchEvidenceCommitter committer, ExecutionPlanBinding planBinding,
        TransferBatch batch, BatchTransportOutcome outcome, int attempt, string observationId, CancellationToken ct)
    {
        var receipt = outcome.Receipt;
        var accepted = Valid(batch, receipt, table);
        var failed = receipt.State == LoadState.Failed && receipt.Label == batch.Label &&
            (receipt.TargetTable is null || receipt.TargetTable == table.TargetTable);
        var evidenceStage = accepted ? BatchEvidenceStage.Verified
            : failed ? BatchEvidenceStage.Failed
            : BatchEvidenceStage.Observed;
        var target = planBinding.ExpectedTarget;
        var evidence = new BatchEvidence
        {
            ProjectName = planBinding.Identity.ProjectName,
            PipelineId = planBinding.Identity.PipelineId,
            MappingHash = planBinding.Identity.MappingHash,
            TargetKey = planBinding.Identity.TargetKey,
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
            Stage = evidenceStage,
            Source = outcome.Source == BatchEvidenceSource.Unknown
                ? BatchEvidenceSource.PutResponse
                : outcome.Source,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            RemoteState = outcome.RemoteStateRaw ?? receipt.Status,
            TransactionId = outcome.TransactionId,
            Rows = outcome.Rows,
            FirstErrorRef = outcome.FirstErrorRef
        };
        var stream = planBinding.Stream(batch.Label);
        var state = await committer.ReadStateAsync(stream, ct);
        var committedBatch = batch with
        {
            Stage = accepted ? BatchStage.Verified : failed ? BatchStage.Failed : BatchStage.Dispatched,
            Receipt = receipt
        };
        var commit = new BatchEvidenceCommit
        {
            Identity = planBinding.Identity,
            Batch = committedBatch,
            Evidence = evidence,
            ExpectedTarget = target,
            ExpectedVersion = state?.Version ?? 0,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(batch.Label, attempt, observationId)
        };
        var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
        if (invalid is not null) throw new InvalidOperationException($"evidence_commit_invalid: {invalid}");
        var result = await committer.CommitAsync(commit, ct);
        switch (result.Outcome)
        {
            case BatchEvidenceCommitOutcome.Applied:
                return;
            case BatchEvidenceCommitOutcome.Duplicate:
                // Duplicate returns the original commit's version; the current state must be re-read before
                // any further decision.
                _ = await committer.ReadStateAsync(stream, ct);
                return;
            case BatchEvidenceCommitOutcome.Conflict:
                throw new InvalidOperationException($"evidence_commit_conflict: {result.ConflictCode ?? "unknown"}");
            case BatchEvidenceCommitOutcome.Unavailable:
                throw new InvalidOperationException("evidence_commit_unavailable");
            default:
                throw new InvalidOperationException("evidence_commit_result_unsupported");
        }
    }
}