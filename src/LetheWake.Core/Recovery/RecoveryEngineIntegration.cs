using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;

namespace LetheWake.Core;

public sealed partial class SyncEngineService
{
    /// <summary>
    /// W1-01: before any recovery work, check the project's *open* (unresolved) work against the
    /// current trusted plan binding — an empty query under a new MappingHash must never be mistaken
    /// for a clean first write while contradictory open work exists.
    /// Closed historical checkpoints/evidence are handled by the existing initialization /
    /// legacy-attestation gates (and by the BeginRunAsync binding audit); they are not stale work.
    /// Only activated when the store exposes the W1 atomic-evidence capability; a legacy store keeps
    /// its baseline behaviour.
    /// </summary>
    private async Task EnsureNoStaleWorkAsync(ExecutionPlanBinding binding, CancellationToken ct)
    {
        if (_stateStore is not IBatchEvidenceCommitter) return;

        if (_stateStore is IRecoveryInventory inventory)
        {
            foreach (var work in await inventory.ListOpenWorkAsync(binding.Identity.ProjectName, ct))
            {
                if (!string.Equals(work.ProjectName, binding.Identity.ProjectName, StringComparison.Ordinal)) continue;
                if (!string.Equals(work.PipelineId, binding.Identity.PipelineId, StringComparison.Ordinal) &&
                    !string.Equals(work.TargetKey, binding.Identity.TargetKey, StringComparison.Ordinal)) continue;

                var check = binding.Check(new ExecutionBindingReference
                {
                    ProjectName = work.ProjectName,
                    PipelineId = work.PipelineId,
                    MappingHash = work.MappingHash,
                    TargetKey = work.TargetKey
                });
                if (!check.IsSame) throw new InvalidOperationException(check.Code);
            }
        }
    }

    /// <summary>
    /// Watermark/side-effect gate: when the W1 atomic evidence capability exists, every open batch is
    /// re-checked against the trusted binding before the progress commit. A single unresolved or
    /// uncertain batch blocks the watermark advance, source acknowledgement, refresh and cleanup.
    /// </summary>
    private async Task EnsureRecoveryLedgerClearAsync(ExecutionPlanBinding binding, CancellationToken ct)
    {
        if (_stateStore is not IBatchEvidenceCommitter committer) return;

        var open = await Journal.GetOpenBatchesAsync(binding.Identity, ct);
        if (open.Count == 0) return;

        var anchors = open
            .Select(batch => RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, batch))
            .ToArray();
        var pass = await new RecoveryBatchScanner(committer).ScanAsync(anchors, null, null, ct);
        var ledger = RecoveryAdjudicator.Adjudicate(pass.Cursor.Snapshots,
            new RecoveryAdjudicationContext { NowUtc = DateTimeOffset.UtcNow });
        if (!ledger.Clear)
        {
            throw new InvalidOperationException("recovery_unresolved_batches");
        }
    }

    /// <summary>
    /// Recheck source identity and the standby ceiling even for an empty round.
    /// A role transition requires a fresh run before publishing a checkpoint.
    /// </summary>
    private static void CheckSourceContinuity(SourceCapabilityFacts? admitted, SourceCapabilityFacts fresh,
        SyncWatermark? current, SyncWatermark next, bool mlog)
    {
        if (admitted is null) return;
        if (!StrategyAdvisor.IsUnobserved(admitted) && StrategyAdvisor.IsUnobserved(fresh))
            throw new InvalidOperationException(StrategyAdvisor.SourceCapabilityUnobservedCode);
        var before = admitted.TimeBoundary;
        var after = fresh.TimeBoundary;
        if (before.DatabaseRole != after.DatabaseRole ||
            (before.IsReadOnly != after.IsReadOnly && before.DatabaseRole != SourceDatabaseRole.Unknown))
            throw new InvalidOperationException(StrategyAdvisor.SourceRoleUnknownCode);

        if (mlog || after.DatabaseRole != SourceDatabaseRole.PhysicalStandby) return;
        if (after.IsReadOnly != true || after.PermissionDenied || after.FutureTimestampObserved ||
            after.BlockerCode is not null || after.SafeVisibleCommitBoundaryUtc is not { } ceiling ||
            after.ReplicationLagSeconds is { } lag && (!double.IsFinite(lag) || lag < 0) ||
            after.VisibilityLagSeconds is { } visible && (!double.IsFinite(visible) || visible < 0) ||
            ceiling < before.SafeVisibleCommitBoundaryUtc)
            throw new InvalidOperationException(StrategyAdvisor.SourceBoundaryUnavailableCode);
        if (ceiling < current?.LastUpdateTime || ceiling < next.LastUpdateTime)
            throw new InvalidOperationException("source_time_ahead_of_boundary");
    }

    private static (SyncWatermark Next, bool CleanupAllowed) ApplySourceCapabilityFacts(
        SourceCapabilityFacts facts, TableSyncConfig input, SyncWatermark? current, SyncWatermark next,
        SyncMode mode, bool mlog)
    {
        // A probe that lost its MLOG observation cannot authorize any incremental commit,
        // even when the run did not observe a new sequence.
        if (mlog && mode == SyncMode.Incremental && StrategyAdvisor.IsUnobserved(facts))
        {
            throw new InvalidOperationException(StrategyAdvisor.SourceCapabilityUnobservedCode);
        }

        // 06-E: MySQL has no reliable source capability facts; its probe is a conservative Unknown
        // ("mysql_capability_facts_unavailable"). That absence is "not applicable", not "unsafe":
        // keep the legacy update-time/lookback increment behaviour (W1 T25 MySQL regression).
        if (!mlog && string.Equals(facts.BlockerCode, "mysql_capability_facts_unavailable",
                StringComparison.Ordinal))
        {
            return (next, true);
        }

        var cleanupAllowed = !mlog ||
            SourceCapabilityWatermark.AllowsSourceLogCleanup(facts, null, null, acknowledging: true);

        if (mlog && mode == SyncMode.Incremental && next.LastSequence is { } observedSequence &&
            (current?.LastSequence is null || current.LastSequence != observedSequence))
        {
            var decision = SourceCapabilityWatermark.DecideMlog(facts.Mlog, current?.LastSequence,
                observedSequence, next.UpdatedAtUtc);
            if (decision.Action == SourceWatermarkAction.Stall)
            {
                throw new InvalidOperationException(decision.ReasonCode);
            }

            if (decision.Action == SourceWatermarkAction.Hold) return (current ?? next, cleanupAllowed);
            if (decision.NextSequence is { } sequence) next = next with { LastSequence = sequence };
            cleanupAllowed = cleanupAllowed && decision.MayAcknowledgeSourceLog;
            return (next, cleanupAllowed);
        }

        if (!mlog && mode == SyncMode.Incremental && next.LastUpdateTime is { } observedTime &&
            (current?.LastUpdateTime is null || current.LastUpdateTime != observedTime))
        {
            var decision = SourceCapabilityWatermark.DecideTime(facts.TimeBoundary, current?.LastUpdateTime,
                observedTime, next.UpdatedAtUtc, input.LookbackSeconds, current?.InitialFloor);
            if (decision.Action == SourceWatermarkAction.Stall)
            {
                throw new InvalidOperationException(decision.ReasonCode);
            }

            if (decision.Action == SourceWatermarkAction.Hold) return (current ?? next, cleanupAllowed);
            if (decision.NextWatermark is { } watermark) next = next with { LastUpdateTime = watermark };
        }

        return (next, cleanupAllowed);
    }
}
