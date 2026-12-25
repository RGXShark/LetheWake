using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Reconciliation;

public sealed record RepairPreview(string PlanId, string AuditId, PipelineIdentity Identity, ComparisonResult Counts,
    string Action, bool CanExecute, string Reason, DateTimeOffset ExpiresAt);

/// <summary>Implemented by an owner of both the snapshot and the target write fence.
/// The lease must reject external mutations, atomically consume the plan id and audit
/// its outcome. A file lock or a checkbox does not grant this capability.</summary>
public interface IFencedRepairLease : IAsyncDisposable
{
    Task<bool> RevalidateAsync(RepairPreview preview, CancellationToken ct);
    Task<bool> ApplyOnceAsync(RepairPreview preview, CancellationToken ct);
    Task<ComparisonResult> ReadBackAsync(CancellationToken ct);
}

public interface IFencedRepairProvider
{
    Task<IFencedRepairLease?> AcquireAsync(RepairPreview preview, CancellationToken ct);
}

public sealed record RepairGrant(string Principal, string PlanId, DateTimeOffset ExpiresAt, long MaxDeletes,
    decimal MaxDeleteRatio, bool AllowEmpty);

public static class ControlledRepair
{
    private static string PlanId(PipelineIdentity identity, string runId, ComparisonResult counts,
        string action, DateTimeOffset expires, string reason) =>
        TablePlan.Hash(new { identity, runId, counts, action, expires, reason });

    private static bool Valid(ComparisonResult counts) =>
        counts.SourceRows >= 0 && counts.TargetRows >= 0 && counts.Missing >= 0 &&
        counts.Extra >= 0 && counts.Changed >= 0 && counts.Missing <= counts.SourceRows &&
        counts.Extra <= counts.TargetRows && counts.SourceRows - counts.Missing == counts.TargetRows - counts.Extra &&
        counts.Changed <= counts.SourceRows - counts.Missing;

    public static RepairPreview Preview(PipelineIdentity identity, AuditSummary audit, VerificationPolicy policy,
        bool providerAvailable, DateTimeOffset now)
    {
        var reason = policy.Ownership != TargetOwnership.Exclusive ? "audit_shared" :
            !audit.Complete || audit.Finished > now || audit.Finished < audit.Started || !Valid(audit.Counts) || audit.MappingHash != identity.MappingHash ? "audit_binding_invalid" :
            audit.Counts.Equal ? "audit_no_difference" :
            audit.State != "fenced_difference" || !providerAvailable ? "audit_fence_required" : "review_required";
        var expires = audit.Finished.AddMinutes(15);
        if (expires <= now && reason == "review_required") reason = "audit_expired";
        var action = reason == "audit_shared" ? "report" :
            reason == "audit_fence_required" ? "isolated_rebuild" : "review";
        var id = PlanId(identity, audit.RunId, audit.Counts, action, expires, reason);
        return new(id,audit.RunId,identity,audit.Counts,action,reason=="review_required",reason,expires);
    }

    public static async Task<ComparisonResult> ExecuteAsync(RepairPreview preview, RepairGrant grant,
        IFencedRepairProvider provider, IRecoveryStore journal, TimeProvider clock, CancellationToken ct)
    {
        bool Authorized() => preview.CanExecute && preview.Reason == "review_required" &&
            preview.Action == "review" && Valid(preview.Counts) && !preview.Counts.Equal &&
            preview.PlanId == PlanId(preview.Identity, preview.AuditId, preview.Counts,
                preview.Action, preview.ExpiresAt, preview.Reason) && grant.PlanId == preview.PlanId &&
            !string.IsNullOrWhiteSpace(grant.Principal) && grant.ExpiresAt > clock.GetUtcNow() &&
            preview.ExpiresAt > clock.GetUtcNow() && grant.MaxDeletes >= preview.Counts.Extra &&
            grant.MaxDeleteRatio is >= 0 and <= 1 &&
            preview.Counts.Extra <= preview.Counts.TargetRows * grant.MaxDeleteRatio &&
            (preview.Counts.SourceRows > 0 || grant.AllowEmpty);
        if (!Authorized()) throw new InvalidOperationException("audit_repair_denied");
        await using var lease = await provider.AcquireAsync(preview,ct);
        if (lease == null || !await lease.RevalidateAsync(preview,ct) ||
            await journal.HasIncompatibleWorkAsync(preview.Identity,ct) ||
            (await journal.GetOpenBatchesAsync(preview.Identity,ct)).Count != 0 ||
            (await journal.GetPendingAsync(preview.Identity,ct)).Count != 0 ||
            !Authorized() || !await lease.ApplyOnceAsync(preview,ct))
            throw new InvalidOperationException("audit_repair_denied");
        var result = await lease.ReadBackAsync(ct);
        if (!result.Equal || result.SourceRows != result.TargetRows || result.SourceRows != preview.Counts.SourceRows)
            throw new InvalidOperationException("audit_repair_unconfirmed");
        return result;
    }
}
