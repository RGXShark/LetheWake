using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Result of checking the original run against the current trusted plan binding. Old work under a
/// different mapping/target (for example after a Directory change reload) is kept in <see cref="OldWork"/>
/// so diagnostics can point at the old batch: an empty query under the new MappingHash never means
/// "clean first write".
/// </summary>
public sealed record RecoveryBindingAudit
{
    public required bool Compatible { get; init; }
    public required string ReasonCode { get; init; }
    public IReadOnlyList<OpenWork> OldWork { get; init; } = [];
    public IReadOnlyList<TransferBatch> OpenBatches { get; init; } = [];

    public bool HasOpenWork => OpenBatches.Count > 0 || OldWork.Count > 0;
    public bool CleanFirstWrite => Compatible && !HasOpenWork;
}

/// <summary>Pure and store-backed plan-binding audits used before registration, recheck, resend and consumption.</summary>
public static class RecoveryBindingAuditor
{
    public static RecoveryBindingAudit Audit(
        RecoveryPlanBinding trusted,
        IEnumerable<TransferBatch>? currentOpenBatches = null,
        IEnumerable<OpenWork>? projectOpenWork = null)
    {
        ArgumentNullException.ThrowIfNull(trusted);
        if (!RecoveryPlanBindingRules.IsWellFormed(trusted))
        {
            return new RecoveryBindingAudit
            {
                Compatible = false,
                ReasonCode = "recovery_trusted_binding_missing"
            };
        }

        var current = currentOpenBatches?.ToArray() ?? [];
        var work = projectOpenWork?.ToArray() ?? [];

        // Old work: same project and (same pipeline or same target key), but not the exact trusted
        // mapping/target/binding tuple. This is what a config reload changing MappingHash produces.
        var old = work
            .Where(w => IsRelevant(trusted, w) && !IsSameBinding(trusted, w))
            .ToArray();

        if (old.Length > 0)
        {
            return new RecoveryBindingAudit
            {
                Compatible = false,
                ReasonCode = "mapping_has_unfinished_work",
                OldWork = old,
                OpenBatches = current
            };
        }

        if (current.Any(b => !SameBinding(b.Binding, trusted.Binding)))
        {
            return new RecoveryBindingAudit
            {
                Compatible = false,
                ReasonCode = "recovery_binding_mismatch",
                OldWork = old,
                OpenBatches = current
            };
        }

        return new RecoveryBindingAudit
        {
            Compatible = true,
            ReasonCode = "bound",
            OldWork = old,
            OpenBatches = current
        };
    }

    /// <summary>Store-backed audit. Capability-limited stores fall back to the incompatible-work probe.</summary>
    public static async Task<RecoveryBindingAudit> AuditAsync(
        IRecoveryStore store, RecoveryPlanBinding trusted, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(trusted);

        if (!RecoveryPlanBindingRules.IsWellFormed(trusted))
        {
            return new RecoveryBindingAudit
            {
                Compatible = false,
                ReasonCode = "recovery_trusted_binding_missing"
            };
        }

        var current = await store.GetOpenBatchesAsync(trusted.Identity, ct).ConfigureAwait(false);
        IReadOnlyList<OpenWork> work = [];
        if (store is IRecoveryInventory inventory)
        {
            work = await inventory.ListOpenWorkAsync(trusted.Identity.ProjectName, ct).ConfigureAwait(false);
        }

        var audit = Audit(trusted, current, work);
        if (audit.Compatible &&
            await store.HasIncompatibleWorkAsync(trusted.Identity, ct).ConfigureAwait(false))
        {
            // The store can see incompatibility the inventory cannot enumerate (or the store has no
            // inventory capability): never claim a clean first write based on an empty query.
            return audit with { Compatible = false, ReasonCode = "mapping_has_unfinished_work" };
        }

        return audit;
    }

    private static bool IsRelevant(RecoveryPlanBinding trusted, OpenWork work)
    {
        var identity = trusted.Identity;
        return string.Equals(work.ProjectName, identity.ProjectName, StringComparison.Ordinal) &&
            (string.Equals(work.PipelineId, identity.PipelineId, StringComparison.Ordinal) ||
             string.Equals(work.TargetKey, identity.TargetKey, StringComparison.Ordinal));
    }

    private static bool IsSameBinding(RecoveryPlanBinding trusted, OpenWork work)
    {
        var identity = trusted.Identity;
        return string.Equals(work.ProjectName, identity.ProjectName, StringComparison.Ordinal) &&
            string.Equals(work.PipelineId, identity.PipelineId, StringComparison.Ordinal) &&
            string.Equals(work.MappingHash, identity.MappingHash, StringComparison.Ordinal) &&
            string.Equals(work.TargetKey, identity.TargetKey, StringComparison.Ordinal) &&
            SameBinding(work.Binding, trusted.Binding);
    }

    /// <summary>
    /// OpenWork.Binding is read back from JSON text, where a null string reads as "". A built-in
    /// pipeline's binding is null; the two spellings of "no binding hash" are the same value.
    /// </summary>
    private static bool SameBinding(string? left, string? right) =>
        string.Equals(string.IsNullOrEmpty(left) ? null : left,
            string.IsNullOrEmpty(right) ? null : right, StringComparison.Ordinal);
}