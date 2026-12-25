using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Recovery;

/// <summary>
/// An operator has independently verified a script's outcome. Only retire that exact item;
/// never execute the script, adjust source progress, or acknowledge a different mapping.
/// </summary>
public static class ManualScriptReview
{
    public static async Task ConfirmAppliedAsync(
        IStateStore store, LetheWakeConfig config, TableSyncConfig table, string operationId,
        string mappingHash, bool confirmedApplied, CancellationToken ct)
    {
        if (!confirmedApplied || string.IsNullOrWhiteSpace(operationId))
        {
            throw new InvalidOperationException("manual_confirmation_required");
        }

        var journal = store as IRecoveryStore ?? throw new InvalidOperationException("durable_state_required");
        var plan = ExecutionBindingFactory.Bind(config, table).Plan;
        if (!string.Equals(mappingHash, plan.MappingHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("manual_mapping_changed");
        }

        await store.InitializeAsync(ct);
        await using var lease = await store.TryAcquireTableLockAsync("target", plan.TargetKey, ct)
            ?? throw new InvalidOperationException("target_busy");
        var candidates = await journal.GetPendingAsync(plan.Identity, ct);
        var item = candidates.SingleOrDefault(op => op.Id == operationId &&
            op.Kind == OperationKind.Script && op.State == OperationState.Manual)
            ?? throw new InvalidOperationException("manual_script_not_found");
        if (item.FormatVersion != 1) throw new InvalidOperationException("recovery_format_unsupported");

        await journal.SaveOperationAsync(plan.Identity, item with
        {
            State = OperationState.Completed,
            Error = null,
            SubmittedAt = DateTimeOffset.UtcNow
        }, ct);
    }
}
