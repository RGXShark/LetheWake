using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Recovery;

/// <summary>The operation a caller is about to perform against the recovery ledger.</summary>
public enum RecoveryOperationKind
{
    SyncWrite = 1,
    InspectReadOnly = 2,
    PartitionRebuild = 3,
    PartitionRecover = 4,
    RecoveryVerify = 5
}

/// <summary>
/// Input of one operation-level ledger gate evaluation. <see cref="TrustedBinding"/> is the same
/// execution-snapshot binding used by the caller's run; it is never rebuilt from persisted rows.
/// </summary>
public sealed record RecoveryOperationGateRequest
{
    public required PipelineIdentity Identity { get; init; }
    public required ExecutionPlanBinding TrustedBinding { get; init; }
    public required RecoveryOperationKind Operation { get; init; }
    /// <summary>Temporary partition owned by the currently executing repair operation (never self-locks when verified).</summary>
    public string? ActiveTemporaryPartition { get; init; }
    public DateOnly? TargetPartitionDay { get; init; }
    public string? ActiveOperationId { get; init; }
    public DateTimeOffset? NowUtc { get; init; }
}

/// <summary>
/// Read-only decision of the operation-level recovery gate. For <see cref="RecoveryOperationKind.InspectReadOnly"/>
/// and <see cref="RecoveryOperationKind.RecoveryVerify"/> both <see cref="Allowed"/> and
/// <see cref="ReadOnlyInspectionAllowed"/> are always true; <see cref="BlockerCode"/> then says why a dangerous
/// action (partition rebuild/recovery) would be blocked. <see cref="Snapshots"/> and <see cref="Ledger"/> contain
/// the complete adjudication of every open batch of the requested identity (never a partial round and never a
/// COUNT-based substitute for per-batch evidence).
/// </summary>
public sealed record RecoveryOperationGateDecision
{
    public required bool Allowed { get; init; }
    public required bool ReadOnlyInspectionAllowed { get; init; }
    public string? BlockerCode { get; init; }
    public int ScannedBatchCount { get; init; }
    public int UnresolvedBatchCount { get; init; }
    public int VisibleMismatchCount { get; init; }
    public IReadOnlyList<string> BlockingLabels { get; init; } = [];
    public IReadOnlyList<string> OwnedLabels { get; init; } = [];
    public IReadOnlyList<RecoveryBatchSnapshot> Snapshots { get; init; } = [];
    public RecoveryLedger? Ledger { get; init; }
}

/// <summary>Language-neutral reason codes emitted by <see cref="RecoveryOperationGate"/>.</summary>
public static class RecoveryOperationGateCodes
{
    public const string TrustedBindingMissing = "recovery_trusted_binding_missing";
    public const string BindingMismatch = "recovery_binding_mismatch";
    public const string FormatUnsupported = "recovery_format_unsupported";
    public const string VisibleRowMismatch = "recovery_visible_row_mismatch";
    public const string UnresolvedBatches = "recovery_unresolved_batches";
    public const string PendingOperationConflict = "recovery_pending_operation_conflict";
    public const string ResumeSyncBeforeRepair = "resume_sync_before_repair";
    public const string MappingHasUnfinishedWork = "mapping_has_unfinished_work";
}

/// <summary>
/// Operation-level gate over the append-only recovery ledger. It scans <b>every</b> open batch of the
/// requested identity with the real <see cref="RecoveryBatchScanner"/> and adjudicates the complete
/// <see cref="RecoveryBatchScanner"/> round with <see cref="RecoveryAdjudicator"/>. It never short-circuits on
/// the first UNKNOWN and never substitutes a table/stream COUNT for per-batch evidence.
/// </summary>
/// <remarks>
/// <para>
/// Dangerous operations (sync write, partition rebuild/recover) are allowed only when every open batch is
/// verified, belongs to the requested identity/trusted target, and either is a resumable main-table batch
/// (sync write only) or is the currently executing repair's own verified temporary partition (the repair never
/// self-locks). Main-table open batches always block a partition repair; another repair's/cleanup's temporary
/// partition, an unresolved temporary partition, an invalid/foreign binding, or another mapping's open work on
/// the same physical target always block a dangerous action.
/// </para>
/// <para>
/// Read-only operations are never blocked by ledger state. They still scan and adjudicate everything so the
/// returned counts, <see cref="RecoveryOperationGateDecision.BlockingLabels"/> and
/// <see cref="RecoveryOperationGateDecision.Ledger"/> are truthful; <see cref="RecoveryOperationGateDecision.BlockerCode"/>
/// describes the blocker a dangerous action would receive.
/// </para>
/// <para>
/// Legacy stores without <see cref="IBatchEvidenceCommitter"/> have no evidence ledger to scan; the gate then
/// falls back to a conservative Stage/TemporaryPartition/Binding judgement (<see cref="RecoveryLedger"/> and
/// <see cref="RecoveryOperationGateDecision.Snapshots"/> stay empty/null, and <c>ScannedBatchCount</c> is the
/// number of open batch rows examined).
/// </para>
/// <para>
/// <see cref="ExecutionPlanBinding"/> exposes no plan-binding hash string, so the frozen request cannot prove
/// the exact <c>PlanCompiler.Binding</c> value. The gate validates the identity, frozen plan identity and expected
/// target; when a batch shares a temporary partition with a pending operation it also requires their binding
/// strings to agree. Callers that hold the binding hash can use the overload with <c>expectedBinding</c> to
/// additionally compare every batch and pending operation against it.
/// </para>
/// </remarks>
public static class RecoveryOperationGate
{
    public static Task<RecoveryOperationGateDecision> EvaluateAsync(
        IRecoveryStore journal, RecoveryOperationGateRequest request, CancellationToken ct) =>
        EvaluateAsync(journal, request, expectedBinding: null, ct: ct);

    /// <summary>
    /// Full gate evaluation. <paramref name="expectedBinding"/> is the optional plan binding hash string from
    /// the same execution snapshot; when supplied, every open batch and pending operation must carry it
    /// (null/empty spellings are treated as the same "no binding hash" value, like the W1 binding auditor).
    /// </summary>
    public static async Task<RecoveryOperationGateDecision> EvaluateAsync(
        IRecoveryStore journal, RecoveryOperationGateRequest request, string? expectedBinding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var now = request.NowUtc ?? DateTimeOffset.UtcNow;
        var readOnly = request.Operation is RecoveryOperationKind.InspectReadOnly or RecoveryOperationKind.RecoveryVerify;
        var operationDefined = Enum.IsDefined(request.Operation);
        // A read-only request reports the blocker the most restrictive dangerous operation (rebuild) would get.
        var effectiveOperation = readOnly ? RecoveryOperationKind.PartitionRebuild : request.Operation;
        var partitionDangerous = effectiveOperation is RecoveryOperationKind.PartitionRebuild or RecoveryOperationKind.PartitionRecover;

        string? blocker = null;
        var blockerRank = int.MaxValue;

        void Note(string code)
        {
            var rank = RankOf(code);
            if (rank < blockerRank)
            {
                blockerRank = rank;
                blocker = code;
            }
        }

        var identity = request.Identity;
        var trusted = request.TrustedBinding;

        if (!operationDefined) Note(RecoveryOperationGateCodes.FormatUnsupported);

        if (trusted is null || trusted.ExpectedTarget is null ||
            !BatchEvidenceCommitRules.IsExpectedTargetValid(trusted.ExpectedTarget))
        {
            Note(RecoveryOperationGateCodes.TrustedBindingMissing);
        }

        if (trusted is not null)
        {
            if (identity is null || !Equals(trusted.Identity, identity) ||
                !string.Equals(trusted.TableName, identity.TableName, StringComparison.Ordinal) ||
                trusted.Plan is null || !Equals(trusted.Plan.Identity, identity) ||
                trusted.ExpectedTarget is { } checkedTarget &&
                !string.Equals(checkedTarget.TargetKey, identity.TargetKey, StringComparison.Ordinal))
            {
                Note(RecoveryOperationGateCodes.BindingMismatch);
            }
        }

        IReadOnlyList<TransferBatch> open = [];
        IReadOnlyList<PendingOperation> pending = [];
        if (identity is not null)
        {
            open = await journal.GetOpenBatchesAsync(identity, ct).ConfigureAwait(false);
            pending = await journal.GetPendingAsync(identity, ct).ConfigureAwait(false);
        }

        // Stable ordinal label order: the same order the coordinator/scanner use for a complete round.
        var ordered = open.OrderBy(batch => batch.Label, StringComparer.Ordinal).ToArray();

        var activeTemp = string.IsNullOrEmpty(request.ActiveTemporaryPartition) ? null : request.ActiveTemporaryPartition;
        var activeId = string.IsNullOrWhiteSpace(request.ActiveOperationId) ? null : request.ActiveOperationId;
        var activeOp = activeId is null
            ? null
            : pending.FirstOrDefault(op => string.Equals(op.Id, activeId, StringComparison.Ordinal));
        var activeClaimValid = activeOp is not null && activeTemp is not null &&
            string.Equals(activeOp.Name, activeTemp, StringComparison.Ordinal) &&
            (activeOp.Kind is OperationKind.Repair or OperationKind.Cleanup) &&
            activeOp.State != OperationState.Completed &&
            (request.TargetPartitionDay is null || activeOp.Day == request.TargetPartitionDay);

        if (partitionDangerous && activeId is not null && !activeClaimValid)
        {
            // The caller claims an active operation that is not an open repair/cleanup of the claimed temp
            // partition (or belongs to another day). Ownership cannot be proven, so never treat its temp as owned.
            Note(RecoveryOperationGateCodes.PendingOperationConflict);
        }

        var snapshots = new List<RecoveryBatchSnapshot>();
        RecoveryLedger? ledger = null;
        var evidenceStore = journal is IBatchEvidenceCommitter;
        var canScan = evidenceStore && identity is not null && trusted?.ExpectedTarget is not null;
        var scannedBatchCount = evidenceStore ? 0 : ordered.Length;

        if (evidenceStore && identity is not null && trusted?.ExpectedTarget is { } expectedTarget)
        {
            // Unlimited budget and no resume cursor: every open batch is probed in one complete round.
            var anchors = ordered
                .Select(batch => RecoveryBatchAnchor.FromBatch(identity, expectedTarget, batch))
                .ToArray();
            var pass = await new RecoveryBatchScanner((IBatchEvidenceCommitter)journal)
                .ScanAsync(anchors, null, null, ct).ConfigureAwait(false);
            snapshots.AddRange(pass.Cursor.Snapshots);
            ledger = RecoveryAdjudicator.Adjudicate(snapshots,
                new RecoveryAdjudicationContext { NowUtc = now });
            scannedBatchCount = snapshots.Count;
        }

        var blockingLabels = new List<string>();
        var blockingSeen = new HashSet<string>(StringComparer.Ordinal);
        var ownedLabels = new List<string>();
        var ownedSeen = new HashSet<string>(StringComparer.Ordinal);
        var unresolvedBatchCount = 0;
        var visibleMismatchCount = 0;

        void AddBlocking(string? label)
        {
            if (!string.IsNullOrEmpty(label) && blockingSeen.Add(label)) blockingLabels.Add(label);
        }

        // Without a trusted target an evidence-capable store cannot be scanned at all; the missing-binding
        // blocker is authoritative and the batches are not misrepresented as stage-verified fallback results.
        var evaluateBatches = !evidenceStore || canScan;
        for (var index = 0; evaluateBatches && index < ordered.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = ordered[index];
            var label = batch.Label;
            var temporary = string.IsNullOrEmpty(batch.TemporaryPartition) ? null : batch.TemporaryPartition;

            var formatOk = batch.FormatVersion == 1 && Enum.IsDefined(batch.Stage) &&
                (batch.Evidence is null || batch.Evidence.FormatVersion == 1);
            var bindingOk = expectedBinding is null || SameBinding(batch.Binding, expectedBinding);
            PendingOperation? related = null;
            if (temporary is not null)
            {
                related = activeClaimValid &&
                    string.Equals(activeOp!.Name, temporary, StringComparison.Ordinal)
                    ? activeOp
                    : pending.FirstOrDefault(op =>
                        (op.Kind is OperationKind.Repair or OperationKind.Cleanup) &&
                        string.Equals(op.Name, temporary, StringComparison.Ordinal));
                if (related is not null && !SameBinding(batch.Binding, related.Binding)) bindingOk = false;
            }

            if (!formatOk) Note(RecoveryOperationGateCodes.FormatUnsupported);
            if (!bindingOk) Note(RecoveryOperationGateCodes.BindingMismatch);
            var batchBad = !formatOk || !bindingOk;

            RecoveryBatchOutcome? outcome = null;
            if (ledger is not null && index < ledger.Batches.Count) outcome = ledger.Batches[index].Outcome;
            var verified = ledger is not null
                ? outcome == RecoveryBatchOutcome.Verified
                : batch.Stage == BatchStage.Verified;

            if (!verified)
            {
                unresolvedBatchCount++;
                if (outcome is RecoveryBatchOutcome.VisibleCountsMissing or RecoveryBatchOutcome.CountMismatch)
                {
                    visibleMismatchCount++;
                    Note(RecoveryOperationGateCodes.VisibleRowMismatch);
                }
                else
                {
                    Note(RecoveryOperationGateCodes.UnresolvedBatches);
                }

                AddBlocking(label);
                continue;
            }

            var owned = activeClaimValid && temporary is not null &&
                string.Equals(temporary, request.ActiveTemporaryPartition, StringComparison.Ordinal) && !batchBad;
            if (owned)
            {
                if (ownedSeen.Add(label)) ownedLabels.Add(label);
                continue;
            }

            if (batchBad) AddBlocking(label);

            if (temporary is null)
            {
                if (partitionDangerous)
                {
                    // A verified PUT into the formal table may still publish after a replacement: resume sync first.
                    Note(RecoveryOperationGateCodes.ResumeSyncBeforeRepair);
                    AddBlocking(label);
                }
                else if (!operationDefined)
                {
                    AddBlocking(label);
                }
                // SyncWrite with only verified main-table batches is the safe resume case and stays allowed.
                continue;
            }

            // A verified temporary partition that is not this repair's own open operation is someone else's
            // work (same or different day/partition): never drop or replace over it.
            Note(RecoveryOperationGateCodes.PendingOperationConflict);
            AddBlocking(label);
        }

        if (evaluateBatches)
        {
            foreach (var op in pending)
            {
                if (op.FormatVersion != 1 || !Enum.IsDefined(op.Kind) || !Enum.IsDefined(op.State))
                {
                    Note(RecoveryOperationGateCodes.FormatUnsupported);
                }

                if (expectedBinding is not null && !SameBinding(op.Binding, expectedBinding))
                {
                    Note(RecoveryOperationGateCodes.BindingMismatch);
                }

                if ((op.Kind is OperationKind.Repair or OperationKind.Cleanup) &&
                    op.State != OperationState.Completed &&
                    (effectiveOperation is RecoveryOperationKind.SyncWrite or RecoveryOperationKind.PartitionRebuild or
                        RecoveryOperationKind.PartitionRecover))
                {
                    // Another open partition repair/cleanup (same or another day) must never be disturbed by a
                    // dangerous operation. Only the explicitly owned active operation is exempt.
                    var isActiveOwner = activeClaimValid &&
                        string.Equals(op.Id, activeId, StringComparison.Ordinal);
                    if (!isActiveOwner) Note(RecoveryOperationGateCodes.PendingOperationConflict);
                }
            }
        }

        var otherMappingLabels = new List<string>();
        if (identity is not null)
        {
            if (journal is IRecoveryInventory inventory)
            {
                var work = await inventory.ListOpenWorkAsync(identity.ProjectName, ct).ConfigureAwait(false);
                foreach (var item in work)
                {
                    if (!string.Equals(item.ProjectName, identity.ProjectName, StringComparison.Ordinal)) continue;
                    if (!string.Equals(item.TargetKey, identity.TargetKey, StringComparison.Ordinal)) continue;
                    var sameIdentity =
                        string.Equals(item.PipelineId, identity.PipelineId, StringComparison.Ordinal) &&
                        string.Equals(item.MappingHash, identity.MappingHash, StringComparison.Ordinal);
                    if (sameIdentity) continue;

                    // Same physical target, different mapping (or another pipeline sharing the target):
                    // its still-open batches/operations are incompatible with a dangerous action here.
                    // Different-target pipelines are never inspected and therefore never starved.
                    otherMappingLabels.Add(item.Label);
                    Note(RecoveryOperationGateCodes.MappingHasUnfinishedWork);
                }
            }
            else if ((effectiveOperation is RecoveryOperationKind.SyncWrite or RecoveryOperationKind.PartitionRebuild
                         or RecoveryOperationKind.PartitionRecover) &&
                     await journal.HasIncompatibleWorkAsync(identity, ct).ConfigureAwait(false))
            {
                // Conservative capability-limited fallback; SqliteStateStore implements the inventory above.
                Note(RecoveryOperationGateCodes.MappingHasUnfinishedWork);
            }

            if (partitionDangerous && journal is ITargetHistory history &&
                await history.HasOtherMappingAsync(identity, ct).ConfigureAwait(false))
            {
                // A committed mapping other than the trusted one already owns this target: partition
                // replacement must not silently take it over. Normal sync writes are not blocked by mere history.
                Note(RecoveryOperationGateCodes.MappingHasUnfinishedWork);
            }
        }

        foreach (var label in otherMappingLabels) AddBlocking(label);

        var allowed = readOnly || operationDefined && blocker is null;
        return new RecoveryOperationGateDecision
        {
            Allowed = allowed,
            // Read-only inspection is never gated by uncertain ledger state, even when the requested dangerous
            // operation is refused (the caller may always fall back to a non-mutating inspection).
            ReadOnlyInspectionAllowed = true,
            BlockerCode = blocker,
            ScannedBatchCount = scannedBatchCount,
            UnresolvedBatchCount = unresolvedBatchCount,
            VisibleMismatchCount = visibleMismatchCount,
            BlockingLabels = blockingLabels.ToArray(),
            OwnedLabels = ownedLabels.ToArray(),
            Snapshots = snapshots.ToArray(),
            Ledger = ledger
        };
    }

    private static int RankOf(string code) => code switch
    {
        RecoveryOperationGateCodes.TrustedBindingMissing => 0,
        RecoveryOperationGateCodes.BindingMismatch => 1,
        RecoveryOperationGateCodes.FormatUnsupported => 2,
        RecoveryOperationGateCodes.VisibleRowMismatch => 3,
        RecoveryOperationGateCodes.UnresolvedBatches => 4,
        RecoveryOperationGateCodes.PendingOperationConflict => 5,
        RecoveryOperationGateCodes.ResumeSyncBeforeRepair => 6,
        RecoveryOperationGateCodes.MappingHasUnfinishedWork => 7,
        _ => int.MaxValue
    };

    /// <summary>
    /// Plan binding strings: null and the empty string are the same "no binding hash" value (OpenWork.Binding is
    /// read back from JSON where a null string reads as ""). Every non-empty value is compared ordinally.
    /// </summary>
    private static bool SameBinding(string? left, string? right) =>
        string.Equals(string.IsNullOrEmpty(left) ? null : left,
            string.IsNullOrEmpty(right) ? null : right, StringComparison.Ordinal);
}
