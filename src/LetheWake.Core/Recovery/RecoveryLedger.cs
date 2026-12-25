using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// The adjudicated standing of one open batch after its append-only evidence has been examined.
/// This is a Core recovery classification; it is deliberately not a shared contract enum.
/// </summary>
public enum RecoveryBatchOutcome
{
    /// <summary>No decisive observation (UNKNOWN, absent, not found or an unrecognised state).</summary>
    Unknown = 0,
    /// <summary>Every identity, range, digest and row-count check passed for the current attempt.</summary>
    Verified = 1,
    /// <summary>Remote VISIBLE but the row-count evidence is absent or incomplete.</summary>
    VisibleCountsMissing = 2,
    /// <summary>Remote COMMITTED / PUBLISH TIMEOUT: wait for visibility, never send again.</summary>
    Committed = 3,
    /// <summary>PREPARE / PRECOMMITTED and similar non-terminal states.</summary>
    InPreparation = 4,
    /// <summary>A trusted observation says the attempt reached the explicit ABORTED terminal state.</summary>
    Aborted = 5,
    /// <summary>The attempt is recorded as definitively failed/rejected.</summary>
    Failed = 6,
    /// <summary>Observations contradict each other (different transaction ids, ABORTED vs VISIBLE, ...).</summary>
    Conflict = 7,
    /// <summary>Unversioned legacy evidence exists for the stream and has not been verified yet.</summary>
    LegacyUnverified = 8,
    /// <summary>Evidence does not belong to the original binding/range/digest, or is malformed.</summary>
    Invalid = 9,
    /// <summary>The local stage is Prepared and no send attempt exists: the only safe retry candidate.</summary>
    PreparedNotSent = 10,
    /// <summary>Local stage Dispatched with no decisive remote evidence: needs a read-only query.</summary>
    DispatchedUnverified = 11,
    /// <summary>The batch was archived by an authorised replacement; it is not a success.</summary>
    Superseded = 12,
    /// <summary>Remote VISIBLE but the observed row counts do not satisfy the immutable range.</summary>
    CountMismatch = 13
}

/// <summary>
/// The immutable identity of one open batch as it was originally recorded. It is built from the
/// persisted <see cref="TransferBatch"/> plus the trusted identity/target; it never derives the
/// expected identity from the evidence being checked.
/// </summary>
public sealed record RecoveryBatchAnchor
{
    public required PipelineIdentity Identity { get; init; }
    public required BatchEvidenceTarget Target { get; init; }
    public required string Label { get; init; }
    public required string Digest { get; init; }
    public required BatchRange Range { get; init; }
    public required BatchStage LocalStage { get; init; }
    public string? Binding { get; init; }

    public BatchEvidenceStream Stream => BatchEvidenceStream.For(Identity, Label);

    /// <summary>The only legal typed query for this batch: complete five-field identity, no suffix matching.</summary>
    public BatchEvidenceQuery Query => new()
    {
        ProjectName = Identity.ProjectName,
        PipelineId = Identity.PipelineId,
        MappingHash = Identity.MappingHash,
        TargetKey = Identity.TargetKey,
        Label = Label
    };

    public static RecoveryBatchAnchor FromBatch(PipelineIdentity identity, BatchEvidenceTarget target, TransferBatch batch)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(batch);
        return new RecoveryBatchAnchor
        {
            Identity = identity,
            Target = target,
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
            LocalStage = batch.Stage,
            Binding = batch.Binding
        };
    }
}

/// <summary>
/// A trusted plan binding frozen from the current execution snapshot: the exact identity, physical
/// target and binding string the plan was compiled from. An original batch anchor must agree with it
/// before any registration, recheck, resend or decision consumption may act.
/// </summary>
public sealed record RecoveryPlanBinding
{
    public required PipelineIdentity Identity { get; init; }
    public required BatchEvidenceTarget Target { get; init; }
    public string? Binding { get; init; }
}

/// <summary>Pure checks between the current trusted plan binding and the original batch anchor.</summary>
public static class RecoveryPlanBindingRules
{
    public static bool IsWellFormed(RecoveryPlanBinding? binding) =>
        binding?.Identity is { } identity && binding.Target is not null &&
        !string.IsNullOrWhiteSpace(identity.ProjectName) &&
        !string.IsNullOrWhiteSpace(identity.PipelineId) &&
        !string.IsNullOrWhiteSpace(identity.MappingHash) &&
        !string.IsNullOrWhiteSpace(identity.TargetKey) &&
        !string.IsNullOrWhiteSpace(identity.TableName) &&
        BatchEvidenceCommitRules.IsExpectedTargetValid(binding.Target) &&
        string.Equals(binding.Identity.TargetKey, binding.Target.TargetKey, StringComparison.Ordinal);

    /// <summary>Returns null when the anchor is bound to the trusted plan, otherwise a machine reason code.</summary>
    public static string? Validate(RecoveryPlanBinding? trusted, RecoveryBatchAnchor? anchor)
    {
        if (!IsWellFormed(trusted)) return "recovery_trusted_binding_missing";
        if (anchor is null) return "recovery_batch_missing";
        if (!Equals(trusted!.Identity, anchor.Identity)) return "recovery_binding_mismatch";
        if (!Equals(trusted.Target, anchor.Target)) return "recovery_target_mismatch";
        if (!string.Equals(trusted.Binding, anchor.Binding, StringComparison.Ordinal)) return "recovery_binding_mismatch";
        if (!RecoveryDecisionBindingRules.IsStreamValid(anchor.Stream)) return "recovery_stream_invalid";
        return null;
    }

    public static bool Matches(RecoveryPlanBinding? trusted, RecoveryBatchAnchor? anchor) => Validate(trusted, anchor) is null;

    public static bool SamePlan(RecoveryPlanBinding? left, RecoveryPlanBinding? right) =>
        left is not null && right is not null &&
        Equals(left.Identity, right.Identity) &&
        Equals(left.Target, right.Target) &&
        string.Equals(left.Binding, right.Binding, StringComparison.Ordinal);
}

/// <summary>Attempt budget of the single legal retry path. Attempts include the original attempt.</summary>
public sealed record RecoveryRetryPolicy
{
    public int MaxAttempts { get; init; } = 3;

    public static RecoveryRetryPolicy Default { get; } = new();

    /// <summary>Existing sink <c>MaxRetries</c> counts retries after the first attempt.</summary>
    public static RecoveryRetryPolicy FromMaxRetries(int maxRetries) =>
        new() { MaxAttempts = Math.Max(1, maxRetries + 1) };
}

/// <summary>Inputs that are not evidence: the fake/real clock, query budget and explicit prohibitions.</summary>
public sealed record RecoveryAdjudicationContext
{
    public DateTimeOffset NowUtc { get; init; }
    /// <summary>Remaining read-only recheck queries in this pass. Zero turns a would-be Recheck into ManualReview.</summary>
    public int RecheckBudgetRemaining { get; init; } = 3;
    public RecoveryRetryPolicy Retry { get; init; } = RecoveryRetryPolicy.Default;
    public TimeSpan RecheckDelay { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>True only after a caller has verified the unversioned legacy observations of every stream.</summary>
    public bool LegacyVerified { get; init; }
    /// <summary>Operator/API supplied explicit prohibitions. Unknown bits reject every action conservatively.</summary>
    public RecoveryProhibition Prohibitions { get; init; } = RecoveryProhibition.None;

    public static RecoveryAdjudicationContext At(DateTimeOffset nowUtc) => new() { NowUtc = nowUtc };
}

/// <summary>The result of adjudicating one open batch (one stream) without mutating anything.</summary>
public sealed record RecoveryBatchReview
{
    public required RecoveryBatchAnchor Anchor { get; init; }
    public BatchEvidenceCommittedState? State { get; init; }
    public required long EvidenceVersion { get; init; }
    /// <summary>Highest attempt number found in the versioned evidence; zero when no attempt exists.</summary>
    public required int Attempt { get; init; }
    /// <summary>The attempt number a permitted SendOriginal would record (1 for an unsent prepared batch).</summary>
    public required int NextAttempt { get; init; }
    public required RecoveryBatchOutcome Outcome { get; init; }
    public required RecoveryDecision Decision { get; init; }
    public BoundRecoveryDecision? BoundDecision { get; init; }
    public IReadOnlyList<BatchEvidence> Evidence { get; init; } = [];
    public IReadOnlyList<BatchEvidence> Legacy { get; init; } = [];
    /// <summary>Rows confirmed by this batch: immutable ExpectedRows only when the batch is Verified.</summary>
    public long ConfirmedRows { get; init; }
    public string? Detail { get; init; }
}

/// <summary>
/// Whole-round ledger over all open batches. It is the only place confirmed rows are summed and the
/// only place the watermark gate is decided. Repeated scans produce the same numbers because evidence
/// is counted once per stream and never summed cumulatively.
/// </summary>
public sealed record RecoveryLedger
{
    public required IReadOnlyList<RecoveryBatchReview> Batches { get; init; }
    public DateTimeOffset EvaluatedAtUtc { get; init; }

    public bool Clear => Batches.All(b => b.Outcome == RecoveryBatchOutcome.Verified);
    public bool HasUncertainWork => !Clear;
    public int UnresolvedCount => Batches.Count(b => b.Outcome != RecoveryBatchOutcome.Verified);
    public long ConfirmedRows => Batches.Where(b => b.Outcome == RecoveryBatchOutcome.Verified).Sum(b => b.Anchor.Range.ExpectedRows);
    public long ExpectedRows => Batches.Sum(b => b.Anchor.Range.ExpectedRows);
    public long OutstandingRows => ExpectedRows - ConfirmedRows;

    public bool MayAdvanceWatermark => RecoveryWatermarkSafety.MayAdvanceWatermark(this);
    public bool MayAcknowledgeSourceLog => RecoveryWatermarkSafety.MayAcknowledgeSourceLog(this);
    public bool MayPurgeSourceLog => RecoveryWatermarkSafety.MayPurgeSourceLog(this);
    public bool MayRefreshDownstream => RecoveryWatermarkSafety.MayRefreshDownstream(this);
    public bool MayReplaceTargetPartition => RecoveryWatermarkSafety.MayReplaceTargetPartition(this);
    public bool ManualReviewRequired => Batches.Any(b => b.Decision.ManualReviewRequired);

    /// <summary>Blockers every decision carries while any batch is unresolved.</summary>
    public RecoveryProhibition GateProhibitions =>
        Clear ? RecoveryProhibition.None : RecoveryWatermarkSafety.ProgressProhibitions;

    /// <summary>A single summary action. Per-batch <see cref="RecoveryBatchReview.Decision"/> remains authoritative.</summary>
    public RecoveryNextAction OverallNextAction
    {
        get
        {
            if (Batches.Count == 0) return RecoveryNextAction.None;
            if (Clear) return RecoveryNextAction.CommitProgress;
            if (Batches.Any(b => b.Decision.NextAction == RecoveryNextAction.ManualReview)) return RecoveryNextAction.ManualReview;
            if (Batches.Any(b => b.Decision.NextAction == RecoveryNextAction.SendOriginal)) return RecoveryNextAction.SendOriginal;
            if (Batches.Any(b => b.Decision.NextAction == RecoveryNextAction.Recheck)) return RecoveryNextAction.Recheck;
            if (Batches.Any(b => b.Decision.NextAction == RecoveryNextAction.Wait)) return RecoveryNextAction.Wait;
            return RecoveryNextAction.ManualReview;
        }
    }

    public RecoveryBatchReview? Single(string label) =>
        Batches.SingleOrDefault(b => string.Equals(b.Anchor.Label, label, StringComparison.Ordinal));
}

/// <summary>
/// Explicit gates around watermark/source-log/downstream/partition side effects. An unresolved or
/// uncertain batch always makes every one of these false and attaches the prohibitions to decisions.
/// </summary>
public static class RecoveryWatermarkSafety
{
    public const RecoveryProhibition ProgressProhibitions =
        RecoveryProhibition.AdvanceWatermark |
        RecoveryProhibition.AcknowledgeSourceLog |
        RecoveryProhibition.PurgeSourceLog |
        RecoveryProhibition.RefreshDownstream |
        RecoveryProhibition.ReplaceTargetPartition |
        RecoveryProhibition.ForceSuccess;

    public static bool MayAdvanceWatermark(RecoveryLedger ledger) => ledger is not null && ledger.Clear;
    public static bool MayAcknowledgeSourceLog(RecoveryLedger ledger) => ledger is not null && ledger.Clear;
    public static bool MayPurgeSourceLog(RecoveryLedger ledger) => ledger is not null && ledger.Clear;
    public static bool MayRefreshDownstream(RecoveryLedger ledger) => ledger is not null && ledger.Clear;
    public static bool MayReplaceTargetPartition(RecoveryLedger ledger) => ledger is not null && ledger.Clear;

    /// <summary>There is never an override: no caller may force a success past the gate.</summary>
    public static bool MayForceSuccess(RecoveryLedger ledger) => false;

    /// <summary>
    /// The prohibitions a decision must carry for the given ledger state. A permitted SendOriginal
    /// keeps the other side-effect blockers but is not itself under <see cref="RecoveryProhibition.Resend"/>.
    /// </summary>
    public static RecoveryProhibition ProhibitionsFor(RecoveryLedger ledger, RecoveryNextAction action)
    {
        if (ledger.Clear) return RecoveryProhibition.None;
        return action == RecoveryNextAction.SendOriginal
            ? ProgressProhibitions
            : ProgressProhibitions | RecoveryProhibition.Resend;
    }

    /// <summary>True when a caller-provided decision explicitly forbids every uncertain side effect.</summary>
    public static bool IsExplicitlyBlocked(RecoveryDecision decision)
    {
        const RecoveryProhibition required = ProgressProhibitions |
            RecoveryProhibition.DeleteEvidence;
        return (decision.Prohibitions & required) == required;
    }
}