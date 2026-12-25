using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>Inputs an operator must prove before even a controlled-replacement preview is allowed.</summary>
public sealed record RecoveryReplacementScope
{
    public string ReplacementRunId { get; init; } = string.Empty;
    /// <summary>Old writers are proven stopped/isolated (no in-flight writer can still commit).</summary>
    public bool OldWritersIsolated { get; init; }
    /// <summary>The source consistency boundary and target identity are proven.</summary>
    public bool SourceBoundaryProven { get; init; }
    public bool TargetIdentityProven { get; init; }
    public IReadOnlyList<DateOnly> AffectedPartitions { get; init; } = [];
    public string? TargetTable { get; init; }
}

/// <summary>
/// A read-only 08a check report, stop point and preview plan. It never switches anything: the only
/// action it can route to is <see cref="RecoveryNextAction.Recover"/> as a W2 preview, and every
/// write/resend side effect stays explicitly prohibited. No method on this type performs I/O.
/// </summary>
public sealed record RecoveryReplacementPreview
{
    public required bool PreviewReady { get; init; }
    public required string ReasonCode { get; init; }
    public required RecoveryNextAction NextAction { get; init; }
    public required RecoveryProhibition Prohibitions { get; init; }
    public required RecoveryDecision Decision { get; init; }
    public IReadOnlyList<string> StopReasons { get; init; } = [];
    public IReadOnlyList<string> AffectedLabels { get; init; } = [];
    public IReadOnlyList<string> AffectedPartitions { get; init; } = [];
    public IReadOnlyList<string> PreviewSteps { get; init; } = [];
    public string StopPoint { get; init; } = "preview_only_before_any_target_switch";
    public bool ExecutedAnySwitch => false;
}

public static class RecoveryReplacementPlanner
{
    /// <summary>Never a success claim, never a resend and never a switch: all side effects stay prohibited.</summary>
    public const RecoveryProhibition PreviewProhibitions =
        RecoveryProhibition.Resend |
        RecoveryProhibition.AdvanceWatermark |
        RecoveryProhibition.AcknowledgeSourceLog |
        RecoveryProhibition.PurgeSourceLog |
        RecoveryProhibition.RefreshDownstream |
        RecoveryProhibition.ReplaceTargetPartition |
        RecoveryProhibition.ForceSuccess;

    public static readonly string[] StandardSteps =
    [
        "freeze_original_evidence_and_binding",
        "confirm_old_writers_isolated",
        "prove_source_boundary_and_target_identity",
        "build_isolated_replacement_target",
        "verify_full_key_and_value_boundary",
        "verify_affected_partitions_and_deletes",
        "obtain_explicit_operator_authorization",
        "register_separate_replacement_run_id",
        "controlled_switch_with_postcheck_w2"
    ];

    public static RecoveryReplacementPreview Preview(RecoveryLedger ledger, RecoveryReplacementScope scope)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(scope);

        var stops = new List<string>();
        foreach (var batch in ledger.Batches.Where(b => b.Outcome != RecoveryBatchOutcome.Verified))
        {
            stops.Add($"unresolved_batch:{batch.Anchor.Label}:{batch.Outcome}");
        }

        if (!scope.OldWritersIsolated) stops.Add("old_writers_not_isolated");
        if (!scope.SourceBoundaryProven) stops.Add("source_boundary_unproven");
        if (!scope.TargetIdentityProven) stops.Add("target_identity_unproven");

        var labels = ledger.Batches.Select(b => b.Anchor.Label).ToArray();
        var partitions = scope.AffectedPartitions.Select(d => d.ToString("yyyy-MM-dd")).ToArray();

        if (stops.Count > 0)
        {
            var blocked = Manual("controlled_recovery_blocked");
            return new RecoveryReplacementPreview
            {
                PreviewReady = false,
                ReasonCode = "controlled_recovery_blocked",
                NextAction = RecoveryNextAction.ManualReview,
                Prohibitions = PreviewProhibitions,
                Decision = blocked,
                StopReasons = stops,
                AffectedLabels = labels,
                AffectedPartitions = partitions,
                PreviewSteps = [],
                StopPoint = "stopped_uncertain_work_no_switch"
            };
        }

        var decision = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.Recover,
            ReasonCode = "controlled_recovery_preview_ready",
            Prohibitions = PreviewProhibitions
        };

        return new RecoveryReplacementPreview
        {
            PreviewReady = true,
            ReasonCode = "controlled_recovery_preview_ready",
            NextAction = RecoveryNextAction.Recover,
            Prohibitions = PreviewProhibitions,
            Decision = decision,
            StopReasons = [],
            AffectedLabels = labels,
            AffectedPartitions = partitions,
            PreviewSteps = StandardSteps,
            StopPoint = "preview_only_before_any_target_switch"
        };
    }

    private static RecoveryDecision Manual(string code) => new()
    {
        NextAction = RecoveryNextAction.ManualReview,
        ReasonCode = code,
        ManualReviewRequired = true,
        ManualReviewCode = code,
        Prohibitions = PreviewProhibitions
    };
}