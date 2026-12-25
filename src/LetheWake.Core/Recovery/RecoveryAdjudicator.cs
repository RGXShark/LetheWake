using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Pure, read-only adjudication of one batch stream's append-only evidence. It is the only place a
/// RecoveryDecision is produced, and therefore the only place a SendOriginal can ever be authorised.
/// It never sends, never appends evidence and never changes the watermark by itself.
/// </summary>
public static class RecoveryAdjudicator
{
    public static RecoveryBatchReview Evaluate(
        RecoveryBatchAnchor anchor,
        BatchEvidenceCommittedState? state,
        IReadOnlyList<BatchEvidence>? versioned,
        IReadOnlyList<BatchEvidence>? legacy,
        RecoveryAdjudicationContext context)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(context);

        var evidence = versioned?.ToArray() ?? [];
        var legacyEvidence = legacy?.ToArray() ?? [];
        var attempt = evidence.Length == 0 ? 0 : evidence.Max(e => e.Attempt);

        if (!RecoveryDecisionBindingRules.IsStreamValid(anchor.Stream))
        {
            return Review(anchor, state, RecoveryBatchOutcome.Invalid, "recovery_stream_invalid",
                evidence, legacyEvidence, attempt, context, manual: true);
        }

        var stateProblem = DescribeStateProblem(anchor, state, evidence);
        if (stateProblem is not null)
        {
            return Review(anchor, state, RecoveryBatchOutcome.Invalid, stateProblem,
                evidence, legacyEvidence, attempt, context, manual: true);
        }

        foreach (var item in evidence)
        {
            var problem = DescribeEvidenceProblem(anchor, item);
            if (problem is not null)
            {
                return Review(anchor, state, RecoveryBatchOutcome.Invalid, problem,
                    evidence, legacyEvidence, attempt, context, manual: true);
            }
        }

        if (evidence.Any(e => e.Attempt <= 0) ||
            legacyEvidence.Length > 0 && !context.LegacyVerified)
        {
            // Attempt 0 means legacy/unknown per the contract, and unversioned records are not
            // a clean first write. Both require an independent read-only verification first.
            return Review(anchor, state, RecoveryBatchOutcome.LegacyUnverified, "legacy_evidence_unverified",
                evidence, legacyEvidence, attempt, context, manual: false);
        }

        if (evidence.Length == 0)
        {
            if (anchor.LocalStage == BatchStage.Prepared)
            {
                var (decision, bound) = DecideAbortedOrPrepared(anchor, state, 0, "prepared_never_sent", context);
                return Finish(anchor, state, RecoveryBatchOutcome.PreparedNotSent, decision, bound,
                    evidence, legacyEvidence, 0, context, detail: null);
            }

            var outcome = anchor.LocalStage == BatchStage.Dispatched
                ? RecoveryBatchOutcome.DispatchedUnverified
                : RecoveryBatchOutcome.Unknown;
            var reason = outcome == RecoveryBatchOutcome.DispatchedUnverified
                ? "dispatched_state_unknown"
                : "load_pending";
            return Review(anchor, state, outcome, reason, evidence, legacyEvidence, 0, context, manual: false);
        }

        var current = evidence.Where(e => e.Attempt == attempt).ToArray();
        var (classified, detail) = Classify(anchor, current);

        if (classified is RecoveryBatchOutcome.Aborted or RecoveryBatchOutcome.PreparedNotSent)
        {
            var reason = classified == RecoveryBatchOutcome.Aborted ? "aborted_retry_authorized" : "prepared_never_sent";
            var (decision, bound) = DecideAbortedOrPrepared(anchor, state, attempt, reason, context);
            return Finish(anchor, state, classified, decision, bound, evidence, legacyEvidence, attempt, context, detail);
        }

        return Review(anchor, state, classified, ReasonFor(classified), evidence, legacyEvidence, attempt,
            context, manual: RequiresManual(classified), detail: detail);
    }

    /// <summary>Returns null when an evidence record matches the anchor's identity, target, digest and range.</summary>
    public static string? EvidenceProblem(RecoveryBatchAnchor anchor, BatchEvidence evidence) =>
        DescribeEvidenceProblem(anchor, evidence);

    /// <summary>Adjudicates a completed scan cursor in batch order, sharing one recheck budget.</summary>
    public static RecoveryLedger Adjudicate(IReadOnlyList<RecoveryBatchSnapshot> snapshots, RecoveryAdjudicationContext context)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(context);

        var remaining = Math.Max(0, context.RecheckBudgetRemaining);
        var reviews = new List<RecoveryBatchReview>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            var review = Evaluate(snapshot.Anchor, snapshot.State, snapshot.Evidence, snapshot.Legacy,
                context with { RecheckBudgetRemaining = remaining });
            if (review.Decision.NextAction == RecoveryNextAction.Recheck) remaining--;
            reviews.Add(review);
        }

        return ToLedger(reviews, context.NowUtc);
    }

    /// <summary>
    /// Applies the whole-round watermark gate: while any batch is unresolved every decision carries
    /// the side-effect prohibitions and can never authorise progress by the binding rules.
    /// </summary>
    public static RecoveryLedger ToLedger(IReadOnlyList<RecoveryBatchReview> reviews, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(reviews);

        var clear = reviews.Count > 0 ? reviews.All(r => r.Outcome == RecoveryBatchOutcome.Verified) : true;
        if (clear)
        {
            return new RecoveryLedger { Batches = reviews.ToArray(), EvaluatedAtUtc = nowUtc };
        }

        var gated = new List<RecoveryBatchReview>(reviews.Count);
        foreach (var review in reviews)
        {
            var resend = review.Decision.NextAction == RecoveryNextAction.SendOriginal;
            var prohibitions = review.Decision.Prohibitions | RecoveryWatermarkSafety.ProgressProhibitions;
            if (!resend) prohibitions |= RecoveryProhibition.Resend;

            var decision = review.Decision with { Prohibitions = prohibitions };
            BoundRecoveryDecision? bound = null;
            if (review.State is { } state && decision.EvidenceVersion == state.Version &&
                decision.NextAction != RecoveryNextAction.None)
            {
                try
                {
                    bound = BoundRecoveryDecision.FromState(state, decision);
                }
                catch (ArgumentException)
                {
                    bound = null;
                }
            }

            gated.Add(review with { Decision = decision, BoundDecision = bound });
        }

        return new RecoveryLedger { Batches = gated.ToArray(), EvaluatedAtUtc = nowUtc };
    }

    private static RecoveryBatchReview Review(
        RecoveryBatchAnchor anchor,
        BatchEvidenceCommittedState? state,
        RecoveryBatchOutcome outcome,
        string reason,
        IReadOnlyList<BatchEvidence> evidence,
        IReadOnlyList<BatchEvidence> legacy,
        int attempt,
        RecoveryAdjudicationContext context,
        bool manual,
        string? detail = null)
    {
        if (RecoveryDecisionBindingRules.HasUnknownProhibitions(context.Prohibitions))
        {
            manual = true;
            reason = "recovery_prohibition_unknown";
        }

        var nextAttempt = attempt + 1;
        var evidenceVersion = state?.Version;
        var baseProhibitions = context.Prohibitions |
            (outcome == RecoveryBatchOutcome.Verified ? RecoveryProhibition.None : RecoveryProhibition.Resend);

        RecoveryDecision decision;
        switch (outcome)
        {
            case RecoveryBatchOutcome.Verified:
                decision = new RecoveryDecision
                {
                    NextAction = RecoveryNextAction.CommitProgress,
                    ReasonCode = "batch_verified",
                    EvidenceVersion = evidenceVersion,
                    Prohibitions = baseProhibitions
                };
                break;
            case RecoveryBatchOutcome.VisibleCountsMissing:
            case RecoveryBatchOutcome.Committed:
            case RecoveryBatchOutcome.InPreparation:
            case RecoveryBatchOutcome.Unknown:
            case RecoveryBatchOutcome.DispatchedUnverified:
            case RecoveryBatchOutcome.LegacyUnverified:
                decision = RecheckOrManual(reason, outcome == RecoveryBatchOutcome.InPreparation,
                    context, evidenceVersion, baseProhibitions);
                break;
            case RecoveryBatchOutcome.Failed:
            case RecoveryBatchOutcome.Conflict:
            case RecoveryBatchOutcome.CountMismatch:
            case RecoveryBatchOutcome.Superseded:
            case RecoveryBatchOutcome.Invalid:
                manual = true;
                decision = Manual(reason, context, evidenceVersion, baseProhibitions);
                break;
            default:
                manual = true;
                decision = Manual("remote_state_unknown", context, evidenceVersion, baseProhibitions);
                break;
        }

        if (manual && decision.NextAction != RecoveryNextAction.ManualReview)
        {
            decision = Manual(reason, context, evidenceVersion, baseProhibitions);
        }

        return new RecoveryBatchReview
        {
            Anchor = anchor,
            State = state,
            EvidenceVersion = evidenceVersion ?? 0,
            Attempt = attempt,
            NextAttempt = nextAttempt,
            Outcome = outcome,
            Decision = decision,
            BoundDecision = Bind(state, decision),
            Evidence = evidence,
            Legacy = legacy,
            ConfirmedRows = outcome == RecoveryBatchOutcome.Verified ? anchor.Range.ExpectedRows : 0,
            Detail = detail
        };
    }

    /// <summary>Builds the only retry-capable decisions, with an explicit eligibility proof.</summary>
    private static (RecoveryDecision Decision, BoundRecoveryDecision? Bound) DecideAbortedOrPrepared(
        RecoveryBatchAnchor anchor, BatchEvidenceCommittedState? state, int attempt, string reason,
        RecoveryAdjudicationContext context)
    {
        var nextAttempt = attempt + 1;
        var evidenceVersion = state?.Version;
        var block = context.Prohibitions | RecoveryProhibition.Resend;

        if (RecoveryDecisionBindingRules.HasUnknownProhibitions(context.Prohibitions))
        {
            var unknown = Manual("recovery_prohibition_unknown", context, evidenceVersion, block);
            return (unknown, Bind(state, unknown));
        }

        if ((context.Prohibitions & RecoveryProhibition.Resend) != 0)
        {
            var prohibited = Manual("resend_prohibited", context, evidenceVersion, block);
            return (prohibited, Bind(state, prohibited));
        }

        if (nextAttempt > context.Retry.MaxAttempts)
        {
            var exhausted = Manual("retry_budget_exhausted", context, evidenceVersion, block);
            return (exhausted, Bind(state, exhausted));
        }

        if (!RecoveryDecisionBindingRules.IsStreamValid(anchor.Stream))
        {
            var invalid = Manual("recovery_stream_invalid", context, evidenceVersion, block);
            return (invalid, Bind(state, invalid));
        }

        var decision = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.SendOriginal,
            ReasonCode = reason,
            EvidenceVersion = evidenceVersion,
            // The original digest, range and target were validated before this point. Keep every
            // other side-effect prohibition explicit; only Resend is not set.
            Prohibitions = context.Prohibitions
        };
        return (decision, Bind(state, decision));
    }

    private static RecoveryDecision RecheckOrManual(string reason, bool wait,
        RecoveryAdjudicationContext context, long? evidenceVersion, RecoveryProhibition prohibitions)
    {
        if (context.RecheckBudgetRemaining <= 0)
        {
            return Manual("recheck_budget_exhausted", context, evidenceVersion, prohibitions);
        }

        return new RecoveryDecision
        {
            NextAction = wait ? RecoveryNextAction.Wait : RecoveryNextAction.Recheck,
            ReasonCode = reason,
            RecheckAfterUtc = context.NowUtc + context.RecheckDelay,
            EvidenceVersion = evidenceVersion,
            Prohibitions = prohibitions
        };
    }

    private static RecoveryDecision Manual(string code, RecoveryAdjudicationContext context, long? evidenceVersion,
        RecoveryProhibition prohibitions) => new()
    {
        NextAction = RecoveryNextAction.ManualReview,
        ReasonCode = code,
        ManualReviewRequired = true,
        ManualReviewCode = code,
        EvidenceVersion = evidenceVersion,
        Prohibitions = prohibitions
    };

    private static BoundRecoveryDecision? Bind(BatchEvidenceCommittedState? state, RecoveryDecision decision)
    {
        if (state is null || decision.EvidenceVersion != state.Version ||
            decision.NextAction == RecoveryNextAction.None ||
            !RecoveryDecisionBindingRules.IsStreamValid(state.Stream))
        {
            return null;
        }

        try
        {
            return BoundRecoveryDecision.FromState(state, decision);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static RecoveryBatchReview Finish(RecoveryBatchAnchor anchor, BatchEvidenceCommittedState? state,
        RecoveryBatchOutcome outcome, RecoveryDecision decision, BoundRecoveryDecision? bound,
        IReadOnlyList<BatchEvidence> evidence, IReadOnlyList<BatchEvidence> legacy, int attempt,
        RecoveryAdjudicationContext context, string? detail) => new()
    {
        Anchor = anchor,
        State = state,
        EvidenceVersion = state?.Version ?? 0,
        Attempt = attempt,
        NextAttempt = attempt + 1,
        Outcome = outcome,
        Decision = decision,
        BoundDecision = bound,
        Evidence = evidence,
        Legacy = legacy,
        ConfirmedRows = 0,
        Detail = detail
    };

    /// <summary>Classifies the observations of the current attempt into one outcome.</summary>
    private static (RecoveryBatchOutcome Outcome, string? Detail) Classify(
        RecoveryBatchAnchor anchor, IReadOnlyList<BatchEvidence> current)
    {
        var expected = anchor.Range.ExpectedRows;
        bool conflict = false, verified = false, visibleMissing = false, visibleMismatch = false;
        bool committed = false, preparing = false, aborted = false, failed = false, superseded = false;

        foreach (var e in current)
        {
            if (e.Stage == BatchEvidenceStage.Superseded)
            {
                superseded = true;
                continue;
            }

            if (e.Stage == BatchEvidenceStage.Conflict)
            {
                conflict = true;
                continue;
            }

            var remote = NormalizeRemote(e.RemoteState);
            if (remote == "LOAD_EVIDENCE_CONFLICT")
            {
                // Explicit marker from the legacy receipt merge (LoadEvidence.Combine conflict):
                // a committed/visible prior receipt contradicted the fresh lookup.
                conflict = true;
                continue;
            }

            if (e.Stage == BatchEvidenceStage.Failed && !IsVisible(remote))
            {
                failed = true;
            }

            if (IsVisible(remote))
            {
                if (!IsTrustedObservationSource(e.Source))
                {
                    // Manual attestation, local journal or unknown provenance is not row-count proof.
                    visibleMissing = true;
                    continue;
                }

                var rows = e.Rows;
                if (rows is null || rows.LoadedRows is null || rows.FilteredRows is null)
                {
                    visibleMissing = true;
                    continue;
                }

                if (rows.LoadedRows == expected && rows.FilteredRows == 0 &&
                    (rows.TotalRows is null || rows.TotalRows == expected) &&
                    (rows.UnselectedRows is null || rows.UnselectedRows == 0))
                {
                    verified = true;
                }
                else
                {
                    visibleMismatch = true;
                }

                continue;
            }

            if (IsAborted(remote))
            {
                aborted = true;
            }
            else if (IsCommitted(remote))
            {
                committed = true;
            }
            else if (IsPreparing(remote))
            {
                preparing = true;
            }
            else if (remote is "FAIL" or "FAILED")
            {
                failed = true;
            }
        }

        // Conflicting transaction ids for the same attempt are never silently merged.
        var transactionIds = current
            .Where(e => !string.IsNullOrWhiteSpace(e.TransactionId))
            .Select(e => e.TransactionId!.Trim())
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (transactionIds > 1) conflict = true;

        // A terminal rejection never coexists with a committed/visible claim.
        if ((aborted || failed) && (verified || visibleMissing || visibleMismatch || committed)) conflict = true;
        if (verified && visibleMismatch) conflict = true;

        // Two observations of the same attempt that both state a count must agree.
        var counted = current.Where(e => e.Rows is not null).Select(e => e.Rows!).ToArray();
        for (var i = 0; i < counted.Length && !conflict; i++)
        {
            for (var j = i + 1; j < counted.Length; j++)
            {
                if (!AgreeOnKnownCounts(counted[i], counted[j]))
                {
                    conflict = true;
                    break;
                }
            }
        }

        if (conflict) return (RecoveryBatchOutcome.Conflict, "observations_contradict");
        if (superseded) return (RecoveryBatchOutcome.Superseded, null);
        if (verified) return (RecoveryBatchOutcome.Verified, null);
        if (visibleMismatch) return (RecoveryBatchOutcome.CountMismatch, "visible_row_count_mismatch");
        if (aborted) return (RecoveryBatchOutcome.Aborted, null);
        if (failed) return (RecoveryBatchOutcome.Failed, null);
        if (visibleMissing) return (RecoveryBatchOutcome.VisibleCountsMissing, "visible_rows_unverified");
        if (committed) return (RecoveryBatchOutcome.Committed, null);
        if (preparing) return (RecoveryBatchOutcome.InPreparation, null);
        return (RecoveryBatchOutcome.Unknown, null);
    }

    private static string? DescribeStateProblem(RecoveryBatchAnchor anchor, BatchEvidenceCommittedState? state,
        IReadOnlyList<BatchEvidence> evidence)
    {
        if (state is null) return null;
        if (state.FormatVersion != 1) return "recovery_format_unsupported";
        if (state.Version <= 0) return "evidence_version_invalid";
        if (state.Stream != anchor.Stream) return "recovery_binding_mismatch";
        if (state.Evidence is null || state.Evidence.FormatVersion != 1) return "recovery_format_unsupported";
        if (evidence.Count == 0) return "evidence_state_mismatch";
        return null;
    }

    private static string? DescribeEvidenceProblem(RecoveryBatchAnchor anchor, BatchEvidence e)
    {
        if (e.FormatVersion != 1) return "recovery_format_unsupported";
        if (e.Attempt <= 0) return null; // handled as legacy_evidence_unverified
        if (e.Stage == BatchEvidenceStage.Unspecified || !Enum.IsDefined(e.Stage)) return "evidence_stage_unspecified";
        if (e.ProjectName != anchor.Identity.ProjectName ||
            e.PipelineId != anchor.Identity.PipelineId ||
            e.MappingHash != anchor.Identity.MappingHash ||
            e.TargetKey != anchor.Identity.TargetKey ||
            e.Label != anchor.Label)
        {
            return "evidence_identity_mismatch";
        }

        if (e.TargetInstance != anchor.Target.TargetInstance ||
            e.TargetDatabase != anchor.Target.TargetDatabase ||
            e.TargetTable != anchor.Target.TargetTable)
        {
            return "evidence_target_mismatch";
        }

        if (!string.Equals(e.Digest, anchor.Digest, StringComparison.Ordinal)) return "recovery_content_changed";
        if (!Equals(e.Range, anchor.Range)) return "recovery_range_changed";
        return null;
    }

    private static string ReasonFor(RecoveryBatchOutcome outcome) => outcome switch
    {
        RecoveryBatchOutcome.Verified => "batch_verified",
        RecoveryBatchOutcome.VisibleCountsMissing => "visible_rows_unverified",
        RecoveryBatchOutcome.Committed => "committed_pending_visible",
        RecoveryBatchOutcome.InPreparation => "preparation_pending",
        RecoveryBatchOutcome.Aborted => "aborted_retry_authorized",
        RecoveryBatchOutcome.Failed => "attempt_failed_terminal",
        RecoveryBatchOutcome.Conflict => "load_evidence_conflict",
        RecoveryBatchOutcome.LegacyUnverified => "legacy_evidence_unverified",
        RecoveryBatchOutcome.Invalid => "evidence_identity_mismatch",
        RecoveryBatchOutcome.PreparedNotSent => "prepared_never_sent",
        RecoveryBatchOutcome.DispatchedUnverified => "dispatched_state_unknown",
        RecoveryBatchOutcome.Superseded => "batch_superseded",
        RecoveryBatchOutcome.CountMismatch => "visible_row_count_mismatch",
        // The legacy machine code for "cannot tell whether the load became visible" is load_pending.
        _ => "load_pending"
    };

    private static bool RequiresManual(RecoveryBatchOutcome outcome) => outcome is
        RecoveryBatchOutcome.Failed or RecoveryBatchOutcome.Conflict or RecoveryBatchOutcome.CountMismatch
        or RecoveryBatchOutcome.Superseded or RecoveryBatchOutcome.Invalid;

    private static bool AgreeOnKnownCounts(BatchRowCounts left, BatchRowCounts right) =>
        Agree(left.LoadedRows, right.LoadedRows) && Agree(left.FilteredRows, right.FilteredRows) &&
        Agree(left.TotalRows, right.TotalRows) && Agree(left.UnselectedRows, right.UnselectedRows);

    private static bool Agree(long? left, long? right) => left is null || right is null || left == right;

    private static string NormalizeRemote(string? state) => (state ?? string.Empty).Trim().ToUpperInvariant();

    private static bool IsVisible(string state) => state is "VISIBLE" or "SUCCESS" or "PUBLISHED";
    private static bool IsAborted(string state) => state is "ABORTED" or "ABORT";
    private static bool IsCommitted(string state) => state is "COMMITTED" or "PUBLISH TIMEOUT" or "PUBLISH_TIMEOUT";
    private static bool IsPreparing(string state) => state is "PREPARE" or "PREPARING" or "PRECOMMITTED" or "PRECOMMIT" or "BEGIN";

    private static bool IsTrustedObservationSource(BatchEvidenceSource source) => source is
        BatchEvidenceSource.PutResponse or BatchEvidenceSource.LoadStateQuery or
        BatchEvidenceSource.TransactionQuery or BatchEvidenceSource.StreamLoadHistoryQuery or
        BatchEvidenceSource.PluginReceipt;
}