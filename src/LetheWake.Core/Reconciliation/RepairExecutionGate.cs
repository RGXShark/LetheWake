using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;

namespace LetheWake.Core.Reconciliation;

/// <summary>
/// W2-R1: execution-point gate for every dangerous partition mutation (rebuild, staged replacement and
/// restart recovery). It composes the frozen 01 <see cref="SyncExecutionGate"/> with the current target
/// readiness facts and the recovery ledger: the final projected target table/schema, the trusted plan
/// binding and the caller's active temporary claim are all evaluated by the same authority used by preflight.
/// Read-only inspection never constructs this gate.
/// </summary>
internal sealed class RepairExecutionGate(
    LetheWakeConfig config,
    TableSyncConfig input,
    TableSyncConfig output,
    TableSchema? sourceSchema,
    TableSchema? outputSchema,
    ExecutionPlanBinding trustedBinding,
    string? planBinding,
    IProvider targetProvider,
    IRecoveryStore journal,
    PreflightOperation operation)
{
    /// <summary>
    /// Evaluates the unified recovery + target gate for one dangerous repair step. Returns only when the
    /// report has no blocking item; every blocker is thrown as the language-neutral machine code. The two
    /// pre-approved recovery-ledger compatibility adaptations are preserved, but only after every target
    /// blocker has been ruled out (a target blocker keeps the report's primary machine code and never
    /// enters either compatibility branch).
    /// </summary>
    public async Task<PreflightReport> EvaluateAsync(RecoveryOperationKind recoveryOperation,
        string? activeTemporaryPartition, string? activeOperationId, DateOnly? targetPartitionDay,
        CancellationToken ct)
    {
        var request = new SyncExecutionGateRequest
        {
            Config = config,
            Input = input,
            Output = output,
            SourceSchema = sourceSchema,
            OutputSchema = outputSchema,
            TrustedBinding = trustedBinding,
            PlanBinding = planBinding,
            Provider = targetProvider,
            Journal = journal,
            Operation = operation,
            RecoveryOperationOverride = recoveryOperation,
            ActiveTemporaryPartition = activeTemporaryPartition,
            ActiveOperationId = activeOperationId,
            TargetPartitionDay = targetPartitionDay,
            SkipSourceStrategy = true
        };

        var report = await SyncExecutionGate.EvaluateBeforeOperationAsync(request, ct).ConfigureAwait(false);
        if (!report.IsBlocked)
        {
            return report;
        }

        var blocking = report.Checks.Where(check => check.BlocksOperation).ToArray();
        if (blocking.Length == 0)
        {
            throw new InvalidOperationException(
                report.PrimaryBlockerCode ?? RecoveryOperationGateCodes.UnresolvedBatches);
        }

        // A definite target blocker (permission denied, missing table/database, schema/key/capacity
        // mismatch, unavailable metadata/evidence/probe, ...) is always authoritative. It never enters
        // either recovery compatibility branch, even when the ledger simultaneously reports unfinished work.
        if (blocking.Any(check => string.Equals(check.Category, "target", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(report.PrimaryBlockerCode ?? blocking[0].Code);
        }

        // SkipSourceStrategy keeps strategy/source checks out of the repair gate; any non-recovery blocker
        // that still arrives is a hard blocker and must not be downgraded.
        if (blocking.Any(check => !string.Equals(check.Category, "recovery", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(report.PrimaryBlockerCode ?? blocking[0].Code);
        }

        var codes = blocking.Select(check => check.Code).Distinct(StringComparer.Ordinal).ToArray();
        if (codes.Length == 0)
        {
            throw new InvalidOperationException(
                report.PrimaryBlockerCode ?? RecoveryOperationGateCodes.UnresolvedBatches);
        }

        if (codes.Length > 1)
        {
            throw new InvalidOperationException(report.PrimaryBlockerCode ?? codes[0]);
        }

        var code = codes[0];

        // Approved compatibility (1): the ledger's only blocker is the label-less closed-history signal
        // from ITargetHistory (a table previously committed under another compatible mapping). The exact
        // RecoveryOperationGate decision confirms there is no open label and the store exposes the full
        // inventory; any actual open work contributes BlockingLabels and stays blocked.
        if (string.Equals(code, RecoveryOperationGateCodes.MappingHasUnfinishedWork, StringComparison.Ordinal) &&
            journal is IRecoveryInventory)
        {
            var decision = await EvaluateLedgerAsync(recoveryOperation, activeTemporaryPartition,
                activeOperationId, targetPartitionDay, ct).ConfigureAwait(false);
            if (decision.BlockingLabels.Count == 0 &&
                (decision.Allowed ||
                 string.Equals(decision.BlockerCode, RecoveryOperationGateCodes.MappingHasUnfinishedWork,
                     StringComparison.Ordinal)))
            {
                return report;
            }
        }

        // Approved compatibility (2): an unresolved batch on the formal table blocks a manual/automatic
        // rebuild with the historical (prefix-preserving) resume_sync_before_repair machine code. Only
        // formal-table batches and only the rebuild-create step (no active temporary claim yet) qualify.
        if (string.Equals(code, RecoveryOperationGateCodes.UnresolvedBatches, StringComparison.Ordinal) &&
            recoveryOperation == RecoveryOperationKind.PartitionRebuild &&
            string.IsNullOrEmpty(activeTemporaryPartition))
        {
            var open = await journal.GetOpenBatchesAsync(trustedBinding.Identity, ct).ConfigureAwait(false);
            if (open.Count > 0 && open.All(batch => batch.TemporaryPartition is null))
            {
                throw new InvalidOperationException(
                    $"{RecoveryOperationGateCodes.UnresolvedBatches}: {RecoveryOperationGateCodes.ResumeSyncBeforeRepair}");
            }
        }

        throw new InvalidOperationException(code);
    }

    private async Task<RecoveryOperationGateDecision> EvaluateLedgerAsync(RecoveryOperationKind recoveryOperation,
        string? activeTemporaryPartition, string? activeOperationId, DateOnly? targetPartitionDay,
        CancellationToken ct)
    {
        var request = new RecoveryOperationGateRequest
        {
            Identity = trustedBinding.Identity,
            TrustedBinding = trustedBinding,
            Operation = recoveryOperation,
            ActiveTemporaryPartition = activeTemporaryPartition,
            ActiveOperationId = activeOperationId,
            TargetPartitionDay = targetPartitionDay,
            NowUtc = DateTimeOffset.UtcNow
        };
        return await RecoveryOperationGate.EvaluateAsync(journal, request, planBinding, ct).ConfigureAwait(false);
    }
}
