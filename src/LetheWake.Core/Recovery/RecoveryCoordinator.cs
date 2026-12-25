using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>Result of a guarded atomic evidence commit performed by the coordinator.</summary>
public sealed record RecoveryRegistrationResult
{
    /// <summary>True when the observation is durably present (Applied or an idempotent Duplicate).</summary>
    public required bool Accepted { get; init; }
    public required string ReasonCode { get; init; }
    public long Version { get; init; }
    public BatchEvidenceCommitOutcome Outcome { get; init; }

    public static RecoveryRegistrationResult Rejected(string reason) => new()
    {
        Accepted = false,
        ReasonCode = reason
    };
}

/// <summary>
/// The recovery coordinator is the single entry point for guarded evidence work: it owns the
/// trusted-plan binding check, the initial registration gate, decision-authorised commits and
/// the link between a budgeted scan and its ledger. It never sends a batch.
/// </summary>
public sealed class RecoveryCoordinator
{
    private readonly IBatchEvidenceCommitter _committer;
    private readonly TimeProvider _clock;

    public RecoveryCoordinator(IBatchEvidenceCommitter committer, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(committer);
        _committer = committer;
        _clock = clock ?? TimeProvider.System;
    }

    public DateTimeOffset UtcNow => _clock.GetUtcNow();

    public RecoveryAdjudicationContext Context(
        RecoveryRetryPolicy? retry = null,
        int recheckBudget = 3,
        RecoveryProhibition prohibitions = RecoveryProhibition.None,
        bool legacyVerified = false) => new()
    {
        NowUtc = UtcNow,
        Retry = retry ?? RecoveryRetryPolicy.Default,
        RecheckBudgetRemaining = recheckBudget,
        Prohibitions = prohibitions,
        LegacyVerified = legacyVerified
    };

    public Task<RecoveryScanPass> ScanAsync(
        IReadOnlyList<RecoveryBatchAnchor> anchors,
        RecoveryScanCursor? resume = null,
        RecoveryScanBudget? budget = null,
        CancellationToken ct = default) =>
        new RecoveryBatchScanner(_committer).ScanAsync(anchors, resume, budget, ct);

    public RecoveryLedger Adjudicate(RecoveryScanCursor cursor, RecoveryAdjudicationContext context)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        return RecoveryAdjudicator.Adjudicate(cursor.Snapshots, context);
    }

    /// <summary>The plan-binding check required before recovery query, retry or decision consumption.</summary>
    public static string? ValidateBindings(RecoveryPlanBinding trusted, IEnumerable<RecoveryBatchAnchor> anchors)
    {
        ArgumentNullException.ThrowIfNull(anchors);
        foreach (var anchor in anchors)
        {
            var problem = RecoveryPlanBindingRules.Validate(trusted, anchor);
            if (problem is not null) return problem;
        }

        return null;
    }

    /// <summary>Scan only after every anchor is proven bound to the current trusted plan.</summary>
    public async Task<RecoveryScanPass> ScanBoundAsync(
        RecoveryPlanBinding trusted,
        IReadOnlyList<RecoveryBatchAnchor> anchors,
        RecoveryScanCursor? resume = null,
        RecoveryScanBudget? budget = null,
        CancellationToken ct = default)
    {
        var problem = ValidateBindings(trusted, anchors);
        if (problem is not null) throw new InvalidOperationException(problem);
        return await ScanAsync(anchors, resume, budget, ct).ConfigureAwait(false);
    }

    /// <summary>Adjudicate only after every scanned anchor is still bound to the current trusted plan.</summary>
    public RecoveryLedger AdjudicateBound(
        RecoveryPlanBinding trusted, RecoveryScanCursor cursor, RecoveryAdjudicationContext context)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        var problem = ValidateBindings(trusted, cursor.Snapshots.Select(s => s.Anchor));
        if (problem is not null) throw new InvalidOperationException(problem);
        return Adjudicate(cursor, context);
    }

    /// <summary>
    /// First registration of a stream: allowed only when the trusted plan binding matches the original
    /// anchor, the stream has no committed state yet, and any unversioned legacy evidence has already
    /// been verified (<paramref name="legacyVerified"/>). A legacy-only stream is never a clean first write.
    /// </summary>
    public async Task<RecoveryRegistrationResult> RegisterInitialAsync(
        RecoveryPlanBinding trusted,
        RecoveryBatchAnchor anchor,
        BatchEvidence evidence,
        TransferBatch batch,
        string observationId,
        bool legacyVerified = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(observationId);

        var binding = RecoveryPlanBindingRules.Validate(trusted, anchor);
        if (binding is not null) return RecoveryRegistrationResult.Rejected(binding);

        if (RecoveryAdjudicator.EvidenceProblem(anchor, evidence) is { } problem)
        {
            return RecoveryRegistrationResult.Rejected(problem);
        }

        var legacy = await _committer.QueryUnversionedLegacyAsync(anchor.Query, ct).ConfigureAwait(false);
        if (!legacyVerified && BatchEvidenceCommitRules.RequiresLegacyVerification(legacy))
        {
            return RecoveryRegistrationResult.Rejected(BatchEvidenceCommitCodes.LegacyEvidenceUnverified);
        }

        var state = await _committer.ReadStateAsync(anchor.Stream, ct).ConfigureAwait(false);
        if (!RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(state))
        {
            return RecoveryRegistrationResult.Rejected(BatchEvidenceCommitCodes.VersionConflict);
        }

        var commit = Commit(anchor, trusted.Target, evidence, batch, expectedVersion: 0, observationId);
        var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
        if (invalid is not null) return RecoveryRegistrationResult.Rejected(invalid);

        return FromCommit(await _committer.CommitAsync(commit, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Commits a follow-up observation (a recheck result or a verified promotion) only when the bound
    /// decision is current for the exact stream/state and authorises the required action. The caller
    /// cannot supply the expected version or the idempotency key: both are derived from the state.
    /// </summary>
    public async Task<RecoveryRegistrationResult> CommitWithDecisionAsync(
        RecoveryPlanBinding trusted,
        RecoveryBatchAnchor anchor,
        BatchEvidence evidence,
        TransferBatch batch,
        BoundRecoveryDecision? decision,
        RecoveryNextAction requiredAction,
        string observationId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(observationId);

        var binding = RecoveryPlanBindingRules.Validate(trusted, anchor);
        if (binding is not null) return RecoveryRegistrationResult.Rejected(binding);

        if (RecoveryAdjudicator.EvidenceProblem(anchor, evidence) is { } problem)
        {
            return RecoveryRegistrationResult.Rejected(problem);
        }

        var state = await _committer.ReadStateAsync(anchor.Stream, ct).ConfigureAwait(false);
        if (state is null ||
            !RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(decision, anchor.Stream, state, requiredAction))
        {
            return RecoveryRegistrationResult.Rejected(BatchEvidenceCommitCodes.DecisionStaleOrMismatched);
        }

        var commit = Commit(anchor, trusted.Target, evidence, batch, state.Version, observationId);
        var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
        if (invalid is not null) return RecoveryRegistrationResult.Rejected(invalid);

        return FromCommit(await _committer.CommitAsync(commit, ct).ConfigureAwait(false));
    }

    private static BatchEvidenceCommit Commit(
        RecoveryBatchAnchor anchor, BatchEvidenceTarget target, BatchEvidence evidence, TransferBatch batch,
        long expectedVersion, string observationId) => new()
    {
        Identity = anchor.Identity,
        Batch = batch,
        Evidence = evidence,
        ExpectedTarget = target,
        ExpectedVersion = expectedVersion,
        IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
            evidence.Label, evidence.Attempt, observationId)
    };

    private static RecoveryRegistrationResult FromCommit(BatchEvidenceCommitResult result) => new()
    {
        Accepted = result.Outcome is BatchEvidenceCommitOutcome.Applied or BatchEvidenceCommitOutcome.Duplicate,
        ReasonCode = result.Outcome switch
        {
            BatchEvidenceCommitOutcome.Applied => "registered",
            BatchEvidenceCommitOutcome.Duplicate => "duplicate",
            BatchEvidenceCommitOutcome.Conflict => result.ConflictCode ?? "evidence_commit_conflict",
            _ => BatchEvidenceCommitCodes.Unavailable
        },
        Version = result.Version,
        Outcome = result.Outcome
    };
}