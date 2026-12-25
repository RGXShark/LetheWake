namespace LetheWake.Contracts;

/// <summary>
/// The single next action a recovery adjudicator permits. Values are append-only: never renumber
/// or reuse an old value. Anything else is forbidden until a new decision is issued.
/// </summary>
public enum RecoveryNextAction
{
    /// <summary>No automatic action. Open work needs no action or is already complete.</summary>
    None = 0,
    /// <summary>Run a read-only remote lookup now (state, transaction or history depending on the reason).</summary>
    Recheck = 1,
    /// <summary>Wait until <see cref="RecoveryDecision.RecheckAfterUtc"/> before rechecking; never resend.</summary>
    Wait = 2,
    /// <summary>Send the original prepared attempt. Only valid after proving it was never sent and its content identity is unchanged.</summary>
    SendOriginal = 3,
    /// <summary>Evidence is complete and verified: commit the progress idempotently.</summary>
    CommitProgress = 4,
    /// <summary>Stop automatic action and escalate to a human. Nothing may be retried or forced to success.</summary>
    ManualReview = 5,
    /// <summary>Controlled recovery preview/route (W2, 08a). Not an automatic resend and not a success claim.</summary>
    Recover = 6
}

/// <summary>
/// Explicit prohibitions attached to a decision. Absence of a flag is not permission; consumers may
/// only perform <see cref="RecoveryDecision.NextAction"/>. Values are stable bit flags.
/// </summary>
[Flags]
public enum RecoveryProhibition
{
    None = 0,
    Resend = 1 << 0,
    AdvanceWatermark = 1 << 1,
    AcknowledgeSourceLog = 1 << 2,
    PurgeSourceLog = 1 << 3,
    RefreshDownstream = 1 << 4,
    ReplaceTargetPartition = 1 << 5,
    DeleteEvidence = 1 << 6,
    ForceSuccess = 1 << 7
}

/// <summary>
/// The adjudicated next step for one unresolved batch/attempt. This is an UNBOUND adjudication payload:
/// producers are Core recovery code; consumers are CLI, Web, the scheduler and Agent tools. Before a
/// consumer may act on it, the producer freezes it against the complete evidence stream identity and the
/// committed <see cref="EvidenceVersion"/> through <see cref="BoundRecoveryDecision"/> (for example with
/// <see cref="BindTo"/>); a consumer never rebinds it from a current object. Consumers may only render the
/// decision and, when <see cref="RecoveryDecisionBindingRules.IsBoundDecisionAuthorized"/> approves the
/// concrete action, execute that explicitly allowed action. <see cref="ReasonCode"/> is a language-neutral
/// machine code.
/// </summary>
public sealed record RecoveryDecision
{
    public required RecoveryNextAction NextAction { get; init; }
    public required string ReasonCode { get; init; }
    /// <summary>Earliest UTC time a Recheck/Wait action may run. Null means no scheduled recheck.</summary>
    public DateTimeOffset? RecheckAfterUtc { get; init; }
    public RecoveryProhibition Prohibitions { get; init; }
    public bool ManualReviewRequired { get; init; }
    /// <summary>Machine code describing the required human review, non-null iff manual review is required.</summary>
    public string? ManualReviewCode { get; init; }
    /// <summary>Monotonic evidence sequence/revision the decision is based on; a confirmation token must bind it.</summary>
    public long? EvidenceVersion { get; init; }
    public int FormatVersion { get; init; } = 1;

    /// <summary>
    /// Freezes this unbound payload against the producer's committed state. The bound stream and evidence
    /// version come from the state, never from a consumer's current object;
    /// <see cref="BoundRecoveryDecision.FromState"/> validates the combination and throws when this
    /// decision is not based on that state. This method adds no serialized member: the frozen
    /// <see cref="RecoveryDecision"/> JSON and the plugin ABI are unchanged.
    /// </summary>
    public BoundRecoveryDecision BindTo(BatchEvidenceCommittedState state) =>
        BoundRecoveryDecision.FromState(state, this);
}