using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Outcome separation, retry proof, explicit prohibitions, legacy evidence and decision binding.</summary>
public sealed class W1C2AdjudicationTests
{
    [Theory]
    [InlineData("UNKNOWN", RecoveryBatchOutcome.Unknown, RecoveryNextAction.Recheck, "load_pending")]
    [InlineData("", RecoveryBatchOutcome.Unknown, RecoveryNextAction.Recheck, "load_pending")]
    [InlineData("something_unrecognised", RecoveryBatchOutcome.Unknown, RecoveryNextAction.Recheck, "load_pending")]
    [InlineData("PREPARE", RecoveryBatchOutcome.InPreparation, RecoveryNextAction.Wait, "preparation_pending")]
    [InlineData("PRECOMMITTED", RecoveryBatchOutcome.InPreparation, RecoveryNextAction.Wait, "preparation_pending")]
    [InlineData("COMMITTED", RecoveryBatchOutcome.Committed, RecoveryNextAction.Recheck, "committed_pending_visible")]
    [InlineData("PUBLISH TIMEOUT", RecoveryBatchOutcome.Committed, RecoveryNextAction.Recheck, "committed_pending_visible")]
    [InlineData("ABORTED", RecoveryBatchOutcome.Aborted, RecoveryNextAction.SendOriginal, "aborted_retry_authorized")]
    public async Task RemoteStates_AreNotConfused_AndOnlyExplicitAbortMayResend(
        string remote, RecoveryBatchOutcome expectedOutcome, RecoveryNextAction expectedAction, string expectedReason)
    {
        var anchor = W1C2Fixtures.Anchor("lw_state");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: remote), BatchStage.Dispatched);

        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        var review = ledger.Batches.Single();
        Assert.Equal(expectedOutcome, review.Outcome);
        Assert.Equal(expectedAction, review.Decision.NextAction);
        Assert.Equal(expectedReason, review.Decision.ReasonCode);
        Assert.Equal(0, ledger.ConfirmedRows);
        Assert.False(ledger.MayAdvanceWatermark);
        Assert.False(ledger.MayAcknowledgeSourceLog);
        Assert.False(ledger.MayPurgeSourceLog);
        Assert.False(ledger.MayRefreshDownstream);
        Assert.False(ledger.MayReplaceTargetPartition);
    }

    [Fact]
    public async Task VisibleWithCompleteMatchingCounts_Verifies_ButMissingOrPartialCountsDoesNot()
    {
        var anchor = W1C2Fixtures.Anchor("lw_visible");

        var missingCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(missingCommitter, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "VISIBLE", rows: null));
        var missing = await W1C2Fixtures.ReviewOneAsync(missingCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, missing.Outcome);
        Assert.Equal(RecoveryNextAction.Recheck, missing.Decision.NextAction);
        Assert.Equal(0, missing.ConfirmedRows);
        Assert.False(missing.Decision.NextAction == RecoveryNextAction.SendOriginal);

        // A table total is not row-count proof: LoadedRows is still unknown.
        var totalsOnlyCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(totalsOnlyCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            remote: "VISIBLE", rows: new BatchRowCounts { TotalRows = 50_000 }));
        var totalsOnly = await W1C2Fixtures.ReviewOneAsync(totalsOnlyCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, totalsOnly.Outcome);

        // Manual attestation can never replace per-batch evidence.
        var manualCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(manualCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            stage: BatchEvidenceStage.Verified, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(),
            source: BatchEvidenceSource.ManualAttestation));
        var manual = await W1C2Fixtures.ReviewOneAsync(manualCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, manual.Outcome);
        Assert.Equal(0, manual.ConfirmedRows);

        // Correct counts verify.
        var goodCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(goodCommitter, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts()),
            BatchStage.Verified);
        var good = await W1C2Fixtures.ReviewOneAsync(goodCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.Verified, good.Outcome);
        Assert.Equal(50_000, good.ConfirmedRows);

        // A count mismatch is a conflict-like manual stop, never Verified.
        var mismatchCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(mismatchCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            remote: "VISIBLE", rows: W1C2Fixtures.Counts(49_999)));
        var mismatch = await W1C2Fixtures.ReviewOneAsync(mismatchCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.CountMismatch, mismatch.Outcome);
        Assert.Equal(RecoveryNextAction.ManualReview, mismatch.Decision.NextAction);
        Assert.True(mismatch.Decision.ManualReviewRequired);
    }

    [Fact]
    public async Task ObservationsThatContradict_AreConflict_AndNeverAutoResolved()
    {
        var anchor = W1C2Fixtures.Anchor("lw_conflict");

        // Two different transaction ids for the same attempt are a conflict, not silently merged.
        var txCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(txCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: "tx-1"), BatchStage.Verified);
        await W1C2Fixtures.CommitAppliedAsync(txCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: "tx-2"),
            BatchStage.Verified, expectedVersion: 1, observationId: "obs-2");
        var txConflict = await W1C2Fixtures.ReviewOneAsync(txCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.Conflict, txConflict.Outcome);
        Assert.Equal(RecoveryNextAction.ManualReview, txConflict.Decision.NextAction);
        Assert.True(txConflict.Decision.ManualReviewRequired);
        Assert.Equal(0, txConflict.ConfirmedRows);

        // ABORTED and VISIBLE for the same attempt cannot both be true.
        var abortCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(abortCommitter, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "ABORTED"));
        await W1C2Fixtures.CommitAppliedAsync(abortCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: "tx-abort-rival"),
            expectedVersion: 1, observationId: "obs-2");
        var abortedVsVisible = await W1C2Fixtures.ReviewOneAsync(abortCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.Conflict, abortedVsVisible.Outcome);
        Assert.Equal(RecoveryNextAction.ManualReview, abortedVsVisible.Decision.NextAction);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, abortedVsVisible.Decision.NextAction);

        // A weaker late observation never downgrades an already Verified record.
        var weakCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(weakCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            stage: BatchEvidenceStage.Verified, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(),
            transactionId: "tx-1"), BatchStage.Verified);
        await W1C2Fixtures.CommitAppliedAsync(weakCommitter, anchor,
            W1C2Fixtures.Evidence(anchor, stage: BatchEvidenceStage.Observed, remote: "VISIBLE", rows: null,
                transactionId: "tx-1"), expectedVersion: 1, observationId: "obs-weak");
        var stillVerified = await W1C2Fixtures.ReviewOneAsync(weakCommitter, anchor);
        Assert.Equal(RecoveryBatchOutcome.Verified, stillVerified.Outcome);
        Assert.Equal(50_000, stillVerified.ConfirmedRows);
    }

    [Theory]
    [InlineData("digest", "recovery_content_changed")]
    [InlineData("range", "recovery_range_changed")]
    [InlineData("target", "evidence_target_mismatch")]
    [InlineData("identity", "evidence_identity_mismatch")]
    [InlineData("format", "recovery_format_unsupported")]
    public async Task EvidenceThatDoesNotMatchTheOriginalBinding_IsInvalid_AndNeverVerifiesOrResends(
        string mutation, string expectedReason)
    {
        var anchor = W1C2Fixtures.Anchor("lw_wrong");
        var good = W1C2Fixtures.Evidence(anchor, stage: BatchEvidenceStage.Verified, remote: "VISIBLE",
            rows: W1C2Fixtures.VerifiedCounts());
        var bad = mutation switch
        {
            "digest" => good with { Digest = new string('f', 64) },
            "range" => good with { Range = anchor.Range with { ExpectedRows = 49_999 } },
            "target" => good with { TargetTable = "other_table" },
            "identity" => good with { MappingHash = "another-mapping" },
            "format" => good with { FormatVersion = 2 },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        // No state: the check is about the evidence record itself against the original anchor.
        var review = RecoveryAdjudicator.Evaluate(anchor, null, [bad], [], W1C2Fixtures.Context());

        Assert.Equal(RecoveryBatchOutcome.Invalid, review.Outcome);
        Assert.Equal(expectedReason, review.Decision.ReasonCode);
        Assert.Equal(RecoveryNextAction.ManualReview, review.Decision.NextAction);
        Assert.True(review.Decision.ManualReviewRequired);
        Assert.Equal(0, review.ConfirmedRows);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, review.Decision.NextAction);
    }

    [Fact]
    public async Task OnlyPreparedNeverSentOrExplicitOkAbort_AuthorizesSendOriginal()
    {
        // Prepared with no evidence: proven never entered the send path.
        var prepared = W1C2Fixtures.Anchor("lw_prepared", localStage: BatchStage.Prepared);
        var preparedCommitter = new InMemoryBatchEvidenceCommitter();
        var preparedLedger = await W1C2Fixtures.ReviewAsync(preparedCommitter, [prepared]);
        var preparedReview = preparedLedger.Batches.Single();
        Assert.Equal(RecoveryBatchOutcome.PreparedNotSent, preparedReview.Outcome);
        Assert.Equal(RecoveryNextAction.SendOriginal, preparedReview.Decision.NextAction);
        Assert.Equal("prepared_never_sent", preparedReview.Decision.ReasonCode);
        Assert.Equal(0, preparedReview.Attempt);
        Assert.Equal(1, preparedReview.NextAttempt);
        Assert.Null(preparedReview.BoundDecision); // no committed state exists yet

        // Dispatched with no evidence is NOT proof of "never sent": recheck only.
        var dispatched = W1C2Fixtures.Anchor("lw_dispatched", localStage: BatchStage.Dispatched);
        var dispatchedLedger = await W1C2Fixtures.ReviewAsync(new InMemoryBatchEvidenceCommitter(), [dispatched]);
        var dispatchedReview = dispatchedLedger.Batches.Single();
        Assert.Equal(RecoveryBatchOutcome.DispatchedUnverified, dispatchedReview.Outcome);
        Assert.Equal(RecoveryNextAction.Recheck, dispatchedReview.Decision.NextAction);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, dispatchedReview.Decision.NextAction);
    }

    [Fact]
    public async Task AbortedRetry_KeepsOriginalAttemptAndBinding_AndStopsAtTheAttemptBudget()
    {
        var anchor = W1C2Fixtures.Anchor("lw_retry");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, attempt: 1, remote: "ABORTED"), BatchStage.Dispatched);

        var retry = new RecoveryRetryPolicy { MaxAttempts = 2 };
        var firstLedger = await W1C2Fixtures.ReviewAsync(committer, [anchor],
            W1C2Fixtures.Context(recheckBudget: 5, retry: retry));
        var first = firstLedger.Batches.Single();
        Assert.Equal(RecoveryBatchOutcome.Aborted, first.Outcome);
        Assert.Equal(RecoveryNextAction.SendOriginal, first.Decision.NextAction);
        Assert.Equal("aborted_retry_authorized", first.Decision.ReasonCode);
        Assert.Equal(1, first.Attempt);
        Assert.Equal(2, first.NextAttempt);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            first.BoundDecision, anchor.Stream, first.State, RecoveryNextAction.SendOriginal));
        Assert.True((first.Decision.Prohibitions & RecoveryWatermarkSafety.ProgressProhibitions) ==
            RecoveryWatermarkSafety.ProgressProhibitions);
        Assert.True((first.Decision.Prohibitions & RecoveryProhibition.Resend) == 0);
        Assert.False(firstLedger.MayAdvanceWatermark);

        // The retry itself records attempt 2 on the same stream/label/binding (no new label).
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, attempt: 2, remote: "ABORTED"),
            BatchStage.Dispatched, expectedVersion: 1, observationId: "attempt-2-aborted");

        var second = (await W1C2Fixtures.ReviewAsync(committer, [anchor],
            W1C2Fixtures.Context(recheckBudget: 5, retry: retry))).Batches.Single();
        Assert.Equal(2, second.Attempt);
        Assert.Equal(3, second.NextAttempt);
        Assert.Equal(RecoveryBatchOutcome.Aborted, second.Outcome);
        Assert.Equal(RecoveryNextAction.ManualReview, second.Decision.NextAction);
        Assert.Equal("retry_budget_exhausted", second.Decision.ReasonCode);
        Assert.True(second.Decision.ManualReviewRequired);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, second.Decision.NextAction);

        // A restart (new coordinator over the same durable state) cannot bypass the budget.
        var restarted = await W1C2Fixtures.ReviewAsync(committer, [anchor],
            W1C2Fixtures.Context(recheckBudget: 5, retry: retry));
        Assert.Equal(RecoveryNextAction.ManualReview, restarted.Batches.Single().Decision.NextAction);
        Assert.Equal(2, restarted.Batches.Single().Attempt);
        Assert.Equal(2, (await committer.ReadStateAsync(anchor.Stream, default))!.Version);
    }

    [Fact]
    public async Task ResendProhibition_AndUnknownProhibitionBits_ExplicitlyBlockSendOriginal()
    {
        var anchor = W1C2Fixtures.Anchor("lw_ban");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "ABORTED"));

        var banned = await W1C2Fixtures.ReviewAsync(committer, [anchor],
            W1C2Fixtures.Context(prohibitions: RecoveryProhibition.Resend));
        var review = banned.Batches.Single();
        Assert.Equal(RecoveryBatchOutcome.Aborted, review.Outcome);
        Assert.Equal(RecoveryNextAction.ManualReview, review.Decision.NextAction);
        Assert.Equal("resend_prohibited", review.Decision.ReasonCode);
        Assert.True(review.Decision.ManualReviewRequired);
        Assert.True((review.Decision.Prohibitions & RecoveryProhibition.Resend) != 0);

        var unknown = await W1C2Fixtures.ReviewAsync(committer, [anchor],
            W1C2Fixtures.Context(prohibitions: (RecoveryProhibition)512));
        var unknownReview = unknown.Batches.Single();
        Assert.Equal(RecoveryNextAction.ManualReview, unknownReview.Decision.NextAction);
        Assert.Equal("recovery_prohibition_unknown", unknownReview.Decision.ReasonCode);

        // Prepared batches are blocked by Resend too.
        var prepared = W1C2Fixtures.Anchor("lw_ban_prepared", localStage: BatchStage.Prepared);
        var preparedBanned = (await W1C2Fixtures.ReviewAsync(new InMemoryBatchEvidenceCommitter(), [prepared],
            W1C2Fixtures.Context(prohibitions: RecoveryProhibition.Resend))).Batches.Single();
        Assert.Equal(RecoveryNextAction.ManualReview, preparedBanned.Decision.NextAction);
        Assert.Equal("resend_prohibited", preparedBanned.Decision.ReasonCode);
    }

    [Fact]
    public async Task NewEvidenceVersion_StalesOldBoundDecision_AndOnlyAuthorizedActionIsConsumable()
    {
        var anchor = W1C2Fixtures.Anchor("lw_bound");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"));

        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        var review = ledger.Batches.Single();
        Assert.Equal(RecoveryNextAction.Recheck, review.Decision.NextAction);
        Assert.NotNull(review.BoundDecision);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            review.BoundDecision, anchor.Stream, review.State, RecoveryNextAction.Recheck));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            review.BoundDecision, anchor.Stream, review.State, RecoveryNextAction.SendOriginal));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            review.BoundDecision, anchor.Stream, review.State, RecoveryNextAction.CommitProgress));

        // Next version makes the previous binding stale.
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts()),
            BatchStage.Dispatched, expectedVersion: 1, observationId: "visible");
        var newState = await committer.ReadStateAsync(anchor.Stream, default);
        Assert.NotNull(newState);
        Assert.Equal(2, newState!.Version);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(review.BoundDecision, newState));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            review.BoundDecision, anchor.Stream, newState, RecoveryNextAction.Recheck));
    }

    [Fact]
    public async Task CommitWithDecision_RequiresCurrentAuthorisedDecision_AndRejectsStaleOrWrongAction()
    {
        var anchor = W1C2Fixtures.Anchor("lw_commit_bound");
        var trusted = W1C2Fixtures.Plan();
        var committer = new InMemoryBatchEvidenceCommitter();
        var coordinator = new RecoveryCoordinator(committer, new W1C2ManualClock(W1C2Fixtures.T0));

        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"));

        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        var review = ledger.Batches.Single();
        Assert.Equal(RecoveryNextAction.Recheck, review.Decision.NextAction);

        var next = W1C2Fixtures.Evidence(anchor, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts());
        var batch = W1C2Fixtures.Batch(anchor, BatchStage.Dispatched);

        var wrongAction = await coordinator.CommitWithDecisionAsync(
            trusted, anchor, next, batch, review.BoundDecision, RecoveryNextAction.CommitProgress,
            "commit-1");
        Assert.False(wrongAction.Accepted);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, wrongAction.ReasonCode);
        Assert.Equal(1, (await committer.ReadStateAsync(anchor.Stream, default))!.Version);

        var staleBinding = await coordinator.CommitWithDecisionAsync(
            W1C2Fixtures.Plan(binding: "other-binding"), anchor, next, batch, review.BoundDecision,
            RecoveryNextAction.Recheck, "commit-1");
        Assert.False(staleBinding.Accepted);
        Assert.Equal("recovery_binding_mismatch", staleBinding.ReasonCode);

        var applied = await coordinator.CommitWithDecisionAsync(
            trusted, anchor, next, batch, review.BoundDecision, RecoveryNextAction.Recheck, "commit-1");
        Assert.True(applied.Accepted);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(2, applied.Version);

        // The very same bound decision is stale after the new version.
        var again = await coordinator.CommitWithDecisionAsync(
            trusted, anchor, W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"), batch,
            review.BoundDecision, RecoveryNextAction.Recheck, "commit-2");
        Assert.False(again.Accepted);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, again.ReasonCode);
        Assert.Equal(2, (await committer.ReadStateAsync(anchor.Stream, default))!.Version);
    }

    [Fact]
    public async Task InitialRegistration_IsGuardedByBinding_LegacyAndExistingState()
    {
        var anchor = W1C2Fixtures.Anchor("lw_register", localStage: BatchStage.Prepared);
        var trusted = W1C2Fixtures.Plan();
        var committer = new InMemoryBatchEvidenceCommitter();
        var coordinator = new RecoveryCoordinator(committer, new W1C2ManualClock(W1C2Fixtures.T0));
        var evidence = W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN");
        var batch = W1C2Fixtures.Batch(anchor, BatchStage.Prepared);

        var wrongPlan = await coordinator.RegisterInitialAsync(
            W1C2Fixtures.Plan(binding: "not-this-plan"), anchor, evidence, batch, "initial");
        Assert.False(wrongPlan.Accepted);
        Assert.Equal("recovery_binding_mismatch", wrongPlan.ReasonCode);
        Assert.Null(await committer.ReadStateAsync(anchor.Stream, default));

        var wrongEvidence = await coordinator.RegisterInitialAsync(
            trusted, anchor, evidence with { Label = "some-other-label" }, W1C2Fixtures.Batch(
                anchor with { Label = "some-other-label" }, BatchStage.Prepared), "initial");
        Assert.False(wrongEvidence.Accepted);
        Assert.Equal("evidence_identity_mismatch", wrongEvidence.ReasonCode);
        Assert.Null(await committer.ReadStateAsync(anchor.Stream, default));

        var first = await coordinator.RegisterInitialAsync(trusted, anchor, evidence, batch, "initial");
        Assert.True(first.Accepted);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        var second = await coordinator.RegisterInitialAsync(trusted, anchor, evidence, batch, "initial");
        Assert.False(second.Accepted);
        Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, second.ReasonCode);
        Assert.Equal(1, (await committer.ReadStateAsync(anchor.Stream, default))!.Version);
    }

    [Fact]
    public async Task LegacyUnversionedEvidence_IsNeverACleanFirstWrite()
    {
        var anchor = W1C2Fixtures.Anchor("lw_legacy");
        var trusted = W1C2Fixtures.Plan();
        var committer = new InMemoryBatchEvidenceCommitter();
        var coordinator = new RecoveryCoordinator(committer, new W1C2ManualClock(W1C2Fixtures.T0));

        // An old, unversioned append exists for the exact stream.
        var legacy = W1C2Fixtures.Evidence(anchor, stage: BatchEvidenceStage.Verified,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), source: BatchEvidenceSource.LoadStateQuery);
        await ((IBatchEvidenceStore)committer).AppendAsync(legacy, default);

        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        var review = ledger.Batches.Single();
        Assert.Equal(RecoveryBatchOutcome.LegacyUnverified, review.Outcome);
        Assert.Equal("legacy_evidence_unverified", review.Decision.ReasonCode);
        Assert.Equal(RecoveryNextAction.Recheck, review.Decision.NextAction);
        Assert.Equal(0, ledger.ConfirmedRows);
        Assert.False(ledger.MayAdvanceWatermark);
        Assert.Single(review.Legacy);
        Assert.Equal(0, review.EvidenceVersion);
        Assert.Null(review.BoundDecision);

        var evidence = W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN");
        var blocked = await coordinator.RegisterInitialAsync(trusted, anchor, evidence,
            W1C2Fixtures.Batch(anchor), "initial");
        Assert.False(blocked.Accepted);
        Assert.Equal(BatchEvidenceCommitCodes.LegacyEvidenceUnverified, blocked.ReasonCode);
        Assert.Null(await committer.ReadStateAsync(anchor.Stream, default));

        // After a human/independent verification the very same stream may start version 1 (still not "clean").
        var verified = await coordinator.RegisterInitialAsync(trusted, anchor, evidence,
            W1C2Fixtures.Batch(anchor), "initial", legacyVerified: true);
        Assert.True(verified.Accepted);
        Assert.Equal(1, verified.Version);

        var aware = await W1C2Fixtures.ReviewAsync(committer, [anchor],
            W1C2Fixtures.Context(legacyVerified: true));
        Assert.Equal(1, aware.Batches.Single().EvidenceVersion);
        Assert.Single(aware.Batches.Single().Legacy);
        Assert.Equal(RecoveryBatchOutcome.Unknown, aware.Batches.Single().Outcome);
    }

    [Fact]
    public async Task VersionedEvidenceWithAttemptZero_IsTreatedAsLegacyUnknown_NotARetry()
    {
        var anchor = W1C2Fixtures.Anchor("lw_attempt_zero", localStage: BatchStage.Prepared);
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, attempt: 0, remote: "UNKNOWN"), BatchStage.Dispatched);

        var review = await W1C2Fixtures.ReviewOneAsync(committer, anchor);
        Assert.Equal(RecoveryBatchOutcome.LegacyUnverified, review.Outcome);
        Assert.Equal(RecoveryNextAction.Recheck, review.Decision.NextAction);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, review.Decision.NextAction);
    }
}