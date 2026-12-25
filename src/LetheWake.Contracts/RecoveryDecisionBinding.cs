namespace LetheWake.Contracts;

/// <summary>
/// A <see cref="RecoveryDecision"/> frozen against the complete evidence stream identity and committed
/// evidence version it was adjudicated from. The producer creates the binding from a
/// <see cref="BatchEvidenceCommittedState"/> (<see cref="FromState"/> or <see cref="RecoveryDecision.BindTo"/>)
/// and hands it to consumers with the decision; a consumer never fills the stream or version in from its
/// current object. A current binding is necessary but not sufficient to act: a consumer must verify the
/// concrete action with <see cref="RecoveryDecisionBindingRules.IsBoundDecisionAuthorized"/>.
/// </summary>
public sealed record BoundRecoveryDecision
{
    /// <summary>The exact five-field stream identity the decision was produced for.</summary>
    public required BatchEvidenceStream Stream { get; init; }
    /// <summary>The committed stream version the decision is based on; always greater than zero.</summary>
    public required long EvidenceVersion { get; init; }
    /// <summary>The unbound adjudication payload; its <see cref="RecoveryDecision.EvidenceVersion"/> must equal <see cref="EvidenceVersion"/>.</summary>
    public required RecoveryDecision Decision { get; init; }
    public int FormatVersion { get; init; } = 1;

    /// <summary>
    /// Freezes <paramref name="decision"/> against the producer's committed <paramref name="state"/>.
    /// The state must have format version 1, a valid five-field stream and a version greater than zero;
    /// the decision must have format version 1, bind exactly that version, carry a defined next action
    /// and a non-blank reason code. The stream and version are copied from the state, never inferred by
    /// the consumer from a current object. This is not an authorization step: a decision whose
    /// <see cref="RecoveryDecision.NextAction"/> conflicts with <see cref="RecoveryDecision.Prohibitions"/>
    /// (or that carries unknown prohibition bits) is still constructible here; that conflict is adjudicated
    /// only by <see cref="RecoveryDecisionBindingRules.IsBoundDecisionAuthorized"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> or <paramref name="decision"/> is null.</exception>
    /// <exception cref="ArgumentException">A format version, stream, evidence version, action or reason code is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="state"/> has a non-positive version.</exception>
    public static BoundRecoveryDecision FromState(BatchEvidenceCommittedState state, RecoveryDecision decision)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(decision);

        if (state.FormatVersion != 1)
        {
            throw new ArgumentException("Unsupported committed-state format version.", nameof(state));
        }

        if (decision.FormatVersion != 1)
        {
            throw new ArgumentException("Unsupported decision format version.", nameof(decision));
        }

        if (!RecoveryDecisionBindingRules.IsStreamValid(state.Stream))
        {
            throw new ArgumentException("The committed-state stream identity is invalid.", nameof(state));
        }

        if (state.Version <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(state), state.Version,
                "The committed-state version must be greater than zero.");
        }

        if (decision.EvidenceVersion is not { } evidenceVersion || evidenceVersion != state.Version)
        {
            throw new ArgumentException("The decision must bind the committed state's evidence version.", nameof(decision));
        }

        if (!Enum.IsDefined(decision.NextAction))
        {
            throw new ArgumentException("The decision's next action is not defined.", nameof(decision));
        }

        if (string.IsNullOrWhiteSpace(decision.ReasonCode))
        {
            throw new ArgumentException("The decision's reason code must not be blank.", nameof(decision));
        }

        return new BoundRecoveryDecision
        {
            Stream = state.Stream,
            EvidenceVersion = state.Version,
            Decision = decision
        };
    }
}

/// <summary>
/// Pure validation rules for the decision-binding contract. Possession of a current binding
/// (<see cref="IsBoundDecisionCurrent"/>) never authorizes an action by itself; the concrete action must
/// pass <see cref="IsBoundDecisionAuthorized"/>. A brand-new stream with no committed state is the only
/// case where the first registration needs no decision; an existing stream is never "initial".
/// <see cref="IsBoundDecisionAuthorized"/> is the single adjudication point for explicit prohibitions:
/// an explicit prohibition wins over a decision's declared action, unknown prohibition bits are rejected
/// conservatively, and known write/resend prohibitions do not blanket-block the read-only actions
/// <see cref="RecoveryNextAction.Recheck"/>, <see cref="RecoveryNextAction.Wait"/>,
/// <see cref="RecoveryNextAction.ManualReview"/> and <see cref="RecoveryNextAction.Recover"/>.
/// </summary>
public static class RecoveryDecisionBindingRules
{
    private const RecoveryProhibition KnownProhibitionsMask =
        RecoveryProhibition.Resend |
        RecoveryProhibition.AdvanceWatermark |
        RecoveryProhibition.AcknowledgeSourceLog |
        RecoveryProhibition.PurgeSourceLog |
        RecoveryProhibition.RefreshDownstream |
        RecoveryProhibition.ReplaceTargetPartition |
        RecoveryProhibition.DeleteEvidence |
        RecoveryProhibition.ForceSuccess;

    /// <summary>True only when all five stream identity fields are present and non-blank.</summary>
    public static bool IsStreamValid(BatchEvidenceStream? stream) =>
        stream is not null &&
        !string.IsNullOrWhiteSpace(stream.ProjectName) &&
        !string.IsNullOrWhiteSpace(stream.PipelineId) &&
        !string.IsNullOrWhiteSpace(stream.MappingHash) &&
        !string.IsNullOrWhiteSpace(stream.TargetKey) &&
        !string.IsNullOrWhiteSpace(stream.Label);

    /// <summary>Only a stream with no committed state at all (null) may perform the first, decision-less registration.</summary>
    public static bool IsInitialRegistrationAllowed(BatchEvidenceCommittedState? state) => state is null;

    /// <summary>
    /// True when <paramref name="prohibitions"/> contains any bit outside the defined
    /// <see cref="RecoveryProhibition"/> flags. Unknown flags must be treated conservatively as prohibiting
    /// every action rather than being ignored.
    /// </summary>
    public static bool HasUnknownProhibitions(RecoveryProhibition prohibitions) =>
        (prohibitions & ~KnownProhibitionsMask) != 0;

    /// <summary>
    /// True when <paramref name="action"/> must not run under the explicit <paramref name="prohibitions"/>.
    /// Undefined and <see cref="RecoveryNextAction.None"/> actions are always prohibited, as are any unknown
    /// prohibition bits. AdvanceWatermark and ForceSuccess prohibit CommitProgress; Resend prohibits
    /// SendOriginal. Known write/resend prohibitions do not block the read-only actions Recheck, Wait,
    /// ManualReview and Recover (which remain subject to the other authorization checks in
    /// <see cref="IsBoundDecisionAuthorized"/>).
    /// </summary>
    public static bool IsActionProhibited(RecoveryNextAction action, RecoveryProhibition prohibitions)
    {
        if (!Enum.IsDefined(action) || action == RecoveryNextAction.None)
        {
            return true;
        }

        if (HasUnknownProhibitions(prohibitions))
        {
            return true;
        }

        return action switch
        {
            RecoveryNextAction.CommitProgress =>
                (prohibitions & (RecoveryProhibition.AdvanceWatermark | RecoveryProhibition.ForceSuccess)) != 0,
            RecoveryNextAction.SendOriginal =>
                (prohibitions & RecoveryProhibition.Resend) != 0,
            RecoveryNextAction.Recheck => false,
            RecoveryNextAction.Wait => false,
            RecoveryNextAction.ManualReview => false,
            RecoveryNextAction.Recover => false,
            _ => true
        };
    }

    /// <summary>
    /// True only when the binding is current for the supplied committed state: both format versions are 1,
    /// the five stream fields match exactly, the state version is positive and equals the outer and inner
    /// evidence versions, and the decision has a defined next action and a non-blank reason code. A null
    /// binding or null state is rejected (a missing state never waives an existing decision). This is a
    /// currency check only and must not be read as authorization for any action. Prohibitions are not a
    /// currency concern: a current binding whose action conflicts with an explicit prohibition or carries
    /// unknown prohibition bits is still rejected by <see cref="IsBoundDecisionAuthorized"/>.
    /// </summary>
    public static bool IsBoundDecisionCurrent(BoundRecoveryDecision? boundDecision, BatchEvidenceCommittedState? state)
    {
        if (boundDecision is null || state is null)
        {
            return false;
        }

        var decision = boundDecision.Decision;
        if (boundDecision.FormatVersion != 1 || state.FormatVersion != 1 || decision is null ||
            decision.FormatVersion != 1)
        {
            return false;
        }

        if (!IsStreamValid(boundDecision.Stream) || !IsStreamValid(state.Stream) ||
            boundDecision.Stream != state.Stream)
        {
            return false;
        }

        if (state.Version <= 0 || boundDecision.EvidenceVersion != state.Version ||
            decision.EvidenceVersion != state.Version)
        {
            return false;
        }

        return Enum.IsDefined(decision.NextAction) && !string.IsNullOrWhiteSpace(decision.ReasonCode);
    }

    /// <summary>
    /// True only when the binding is current (see <see cref="IsBoundDecisionCurrent"/>) and the caller's
    /// trusted expected stream equals the bound stream, the required action is a defined non-None action
    /// that equals <see cref="RecoveryDecision.NextAction"/>, and a decision that requires manual review
    /// authorizes nothing except <see cref="RecoveryNextAction.ManualReview"/>. This is the single
    /// authorization entry for action/prohibition adjudication: an explicit prohibition wins over the
    /// decision's declared action (see <see cref="IsActionProhibited"/>), and any unknown prohibition bit
    /// rejects the action conservatively. Known write/resend prohibitions do not by themselves deny the
    /// read-only actions Recheck, Wait, ManualReview and Recover.
    /// </summary>
    public static bool IsBoundDecisionAuthorized(
        BoundRecoveryDecision? boundDecision,
        BatchEvidenceStream? expectedStream,
        BatchEvidenceCommittedState? state,
        RecoveryNextAction requiredAction)
    {
        if (boundDecision is null || !IsBoundDecisionCurrent(boundDecision, state))
        {
            return false;
        }

        if (!IsStreamValid(expectedStream) || boundDecision.Stream != expectedStream)
        {
            return false;
        }

        if (!Enum.IsDefined(requiredAction) || requiredAction == RecoveryNextAction.None)
        {
            return false;
        }

        var decision = boundDecision.Decision;
        if (decision is null || decision.NextAction != requiredAction)
        {
            return false;
        }

        if (decision.ManualReviewRequired && requiredAction != RecoveryNextAction.ManualReview)
        {
            return false;
        }

        if (IsActionProhibited(requiredAction, decision.Prohibitions))
        {
            return false;
        }

        return true;
    }
}
