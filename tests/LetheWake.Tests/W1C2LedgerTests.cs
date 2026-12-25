using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>F3 five-batch ledger, F2 five-restart ledger and the budgeted, resumable scanner.</summary>
public sealed class W1C2LedgerTests
{
    [Fact]
    public async Task F3_FiveBatches_150000_Then_200000_AndUnknownStillBlocksWatermark()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var anchors = Enumerable.Range(0, 5)
            .Select(i => W1C2Fixtures.Anchor($"lw_f3_{i + 1:D2}", expectedRows: 50_000, ordinal: i))
            .ToArray();

        // Three batches fully verified (262/261/263 in the field sample).
        for (var i = 0; i < 3; i++)
        {
            var verified = W1C2Fixtures.Evidence(anchors[i], stage: BatchEvidenceStage.Verified,
                remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: $"26{i + 1}");
            await W1C2Fixtures.CommitAppliedAsync(committer, anchors[i], verified,
                BatchStage.Verified, expectedVersion: 0, observationId: "v1");
        }

        // 4th: remote VISIBLE, row-count evidence missing (264 visible).
        var visible = W1C2Fixtures.Evidence(anchors[3], stage: BatchEvidenceStage.Observed,
            remote: "VISIBLE", rows: null, transactionId: "264");
        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[3], visible,
            BatchStage.Dispatched, expectedVersion: 0, observationId: "visible-no-counts");

        // 5th: UNKNOWN.
        var unknown = W1C2Fixtures.Evidence(anchors[4], stage: BatchEvidenceStage.Observed,
            remote: "UNKNOWN", rows: null);
        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[4], unknown,
            BatchStage.Dispatched, expectedVersion: 0, observationId: "unknown");

        var ledger = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));

        Assert.False(ledger.Clear);
        Assert.Equal(150_000, ledger.ConfirmedRows);
        Assert.Equal(250_000, ledger.ExpectedRows);
        Assert.Equal(100_000, ledger.OutstandingRows);
        Assert.Equal(2, ledger.UnresolvedCount);
        Assert.False(ledger.MayAdvanceWatermark);
        Assert.False(ledger.MayAcknowledgeSourceLog);
        Assert.False(ledger.MayPurgeSourceLog);
        Assert.False(ledger.MayRefreshDownstream);
        Assert.False(ledger.MayReplaceTargetPartition);

        Assert.Equal(RecoveryBatchOutcome.Verified, ledger.Batches[0].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Verified, ledger.Batches[1].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Verified, ledger.Batches[2].Outcome);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, ledger.Batches[3].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Unknown, ledger.Batches[4].Outcome);
        Assert.Equal(RecoveryNextAction.Recheck, ledger.Batches[3].Decision.NextAction);
        Assert.Equal(RecoveryNextAction.Recheck, ledger.Batches[4].Decision.NextAction);

        // While unresolved, every decision carries the explicit side-effect prohibitions ...
        foreach (var review in ledger.Batches)
        {
            Assert.True((review.Decision.Prohibitions & RecoveryWatermarkSafety.ProgressProhibitions) ==
                RecoveryWatermarkSafety.ProgressProhibitions);
            Assert.True((review.Decision.Prohibitions & RecoveryProhibition.Resend) != 0);
            // ... and even a Verified batch's CommitProgress is not authorised for consumption.
            Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                review.BoundDecision, review.Anchor.Stream, review.State, RecoveryNextAction.CommitProgress));
        }

        // Re-scanning without new evidence must never add rows again.
        for (var repeat = 0; repeat < 3; repeat++)
        {
            var again = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));
            Assert.Equal(150_000, again.ConfirmedRows);
        }

        // Fill in the missing row-count proof for the VISIBLE batch (same attempt, new logical observation).
        var counts = W1C2Fixtures.Evidence(anchors[3], stage: BatchEvidenceStage.Observed,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: "264");
        var countResult = await W1C2Fixtures.CommitAppliedAsync(committer, anchors[3], counts,
            BatchStage.Dispatched, expectedVersion: 1, observationId: "visible-counts");
        Assert.Equal(2, countResult.Version);

        var afterCounts = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));
        Assert.Equal(200_000, afterCounts.ConfirmedRows);
        Assert.Equal(RecoveryBatchOutcome.Verified, afterCounts.Batches[3].Outcome);
        Assert.False(afterCounts.Clear);
        Assert.Equal(RecoveryBatchOutcome.Unknown, afterCounts.Batches[4].Outcome);
        Assert.False(afterCounts.MayAdvanceWatermark);
        Assert.Equal(1, afterCounts.UnresolvedCount);

        // Repeating the query still counts 200,000 once.
        Assert.Equal(200_000, (await W1C2Fixtures.ReviewAsync(committer, anchors)).ConfirmedRows);
        Assert.Equal(200_000, (await W1C2Fixtures.ReviewAsync(committer, anchors)).ConfirmedRows);

        // Finally prove the last UNKNOWN batch: only now is the ledger clear and progress permitted.
        var last = W1C2Fixtures.Evidence(anchors[4], stage: BatchEvidenceStage.Verified,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts());
        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[4], last, BatchStage.Verified,
            expectedVersion: 1, observationId: "visible-final");

        var clear = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));
        Assert.True(clear.Clear);
        Assert.Equal(250_000, clear.ConfirmedRows);
        Assert.Equal(0, clear.UnresolvedCount);
        Assert.True(clear.MayAdvanceWatermark);
        Assert.True(clear.MayAcknowledgeSourceLog);
        Assert.True(clear.MayRefreshDownstream);
        Assert.True(clear.MayReplaceTargetPartition);
        Assert.Equal(RecoveryNextAction.CommitProgress, clear.OverallNextAction);
        foreach (var review in clear.Batches)
        {
            Assert.Equal(RecoveryNextAction.CommitProgress, review.Decision.NextAction);
            Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
                review.BoundDecision, review.Anchor.Stream, review.State, RecoveryNextAction.CommitProgress));
        }
    }

    [Fact]
    public async Task F3_ReplayingTheSameLogicalObservation_IsDuplicate_NotANewCount()
    {
        var anchor = W1C2Fixtures.Anchor("lw_f3_dup", expectedRows: 50_000);
        var committer = new InMemoryBatchEvidenceCommitter();
        var verified = W1C2Fixtures.Evidence(anchor, stage: BatchEvidenceStage.Verified,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts());
        var commit = W1C2Fixtures.Commit(anchor, verified, BatchStage.Verified, 0, "obs-stable");

        var first = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        var replay = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replay.Outcome);
        Assert.Equal(1, replay.Version);

        var state = await committer.ReadStateAsync(anchor.Stream, default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);

        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        Assert.Equal(50_000, ledger.ConfirmedRows);

        // A different logical observation of the same stage needs its own observation id/key.
        var second = W1C2Fixtures.Evidence(anchor, stage: BatchEvidenceStage.Verified,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: "t-2");
        var applied = await committer.CommitAsync(
            W1C2Fixtures.Commit(anchor, second, BatchStage.Verified, 1, "obs-other"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(2, applied.Version);

        // ... and still counts the batch exactly once, not once per observation.
        var again = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        Assert.Equal(50_000, again.ConfirmedRows);
    }

    [Fact]
    public async Task F2_FiveRestartsWithUnknown_NeverResendSucceedOrAdvanceWatermark_ThenLateEvidenceCompletes()
    {
        var anchor = W1C2Fixtures.Anchor("lw_f2_unknown");
        var committer = new InMemoryBatchEvidenceCommitter();
        var unknown = W1C2Fixtures.Evidence(anchor, attempt: 1, stage: BatchEvidenceStage.Observed, remote: "UNKNOWN");
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor, unknown, BatchStage.Dispatched, 0, "unknown-1");

        var remaining = 5;
        RecoveryBatchReview? lastReview = null;
        for (var restart = 1; restart <= 5; restart++)
        {
            var clock = new W1C2ManualClock(W1C2Fixtures.T0.AddMinutes(restart));
            var coordinator = new RecoveryCoordinator(committer, clock);
            var pass = await coordinator.ScanAsync([anchor], null, null, default);
            var ledger = coordinator.Adjudicate(pass.Cursor, coordinator.Context(recheckBudget: remaining));
            lastReview = ledger.Batches.Single();

            Assert.False(ledger.Clear);
            Assert.Equal(0, ledger.ConfirmedRows);
            Assert.False(ledger.MayAdvanceWatermark);
            Assert.False(ledger.MayAcknowledgeSourceLog);
            Assert.False(ledger.MayPurgeSourceLog);
            Assert.False(ledger.MayRefreshDownstream);
            Assert.False(ledger.MayReplaceTargetPartition);
            Assert.NotEqual(RecoveryNextAction.SendOriginal, lastReview.Decision.NextAction);
            Assert.Equal(RecoveryNextAction.Recheck, lastReview.Decision.NextAction);
            Assert.Equal("load_pending", lastReview.Decision.ReasonCode);
            Assert.NotNull(lastReview.Decision.RecheckAfterUtc);
            Assert.Equal(W1C2Fixtures.T0.AddMinutes(restart) + TimeSpan.FromSeconds(30),
                lastReview.Decision.RecheckAfterUtc);
            Assert.Equal(1, lastReview.Attempt);
            Assert.Equal(2, lastReview.NextAttempt);
            Assert.Equal(1, lastReview.EvidenceVersion);
            Assert.Equal(1, (await committer.ReadStateAsync(anchor.Stream, default))!.Version);
            Assert.Single(committer.Snapshot()); // no new evidence, no new label, no write from adjudication
            Assert.True((lastReview.Decision.Prohibitions & RecoveryProhibition.Resend) != 0);

            remaining--;
        }

        Assert.Equal(0, remaining);

        // Budget exhausted: the next restart must stop for manual review instead of polling forever.
        var exhaustedClock = new W1C2ManualClock(W1C2Fixtures.T0.AddMinutes(6));
        var exhaustedCoordinator = new RecoveryCoordinator(committer, exhaustedClock);
        var exhaustedPass = await exhaustedCoordinator.ScanAsync([anchor], null, null, default);
        var exhausted = exhaustedCoordinator.Adjudicate(exhaustedPass.Cursor,
            exhaustedCoordinator.Context(recheckBudget: remaining));
        var manual = exhausted.Batches.Single();
        Assert.Equal(RecoveryBatchOutcome.Unknown, manual.Outcome);
        Assert.Equal(RecoveryNextAction.ManualReview, manual.Decision.NextAction);
        Assert.True(manual.Decision.ManualReviewRequired);
        Assert.Equal("recheck_budget_exhausted", manual.Decision.ManualReviewCode);
        Assert.False(exhausted.MayAdvanceWatermark);
        Assert.Equal(0, exhausted.ConfirmedRows);

        // A bound decision from the old version is stale after later evidence arrives.
        var oldBound = lastReview!.BoundDecision;
        Assert.NotNull(oldBound);

        var late = W1C2Fixtures.Evidence(anchor, attempt: 1, stage: BatchEvidenceStage.Observed,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts());
        var lateResult = await W1C2Fixtures.CommitAppliedAsync(committer, anchor, late,
            BatchStage.Dispatched, expectedVersion: 1, observationId: "late-visible");
        Assert.Equal(2, lateResult.Version);
        var stateAfterLate = await committer.ReadStateAsync(anchor.Stream, default);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            oldBound, anchor.Stream, stateAfterLate, RecoveryNextAction.Recheck));

        // No new pipeline is needed: the same stream now verifies.
        var verified = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        Assert.True(verified.Clear);
        Assert.Equal(50_000, verified.ConfirmedRows);
        Assert.True(verified.MayAdvanceWatermark);
        Assert.Equal(RecoveryNextAction.CommitProgress, verified.Batches.Single().Decision.NextAction);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            verified.Batches.Single().BoundDecision, anchor.Stream, verified.Batches.Single().State,
            RecoveryNextAction.CommitProgress));
        Assert.Equal(1, verified.Batches.Single().Attempt);
    }

    [Fact]
    public async Task FirstUnknownDoesNotBlockLaterBatches_AndBudgetedScanResumesToTheSameLedger()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var anchors = Enumerable.Range(0, 5)
            .Select(i => W1C2Fixtures.Anchor($"lw_scan_{i:D2}", expectedRows: 50_000, ordinal: i))
            .ToArray();

        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[0],
            W1C2Fixtures.Evidence(anchors[0], remote: "UNKNOWN"), BatchStage.Dispatched);
        for (var i = 1; i <= 3; i++)
        {
            await W1C2Fixtures.CommitAppliedAsync(committer, anchors[i],
                W1C2Fixtures.Evidence(anchors[i], stage: BatchEvidenceStage.Verified,
                    remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts()), BatchStage.Verified);
        }

        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[4],
            W1C2Fixtures.Evidence(anchors[4], remote: "VISIBLE", rows: null), BatchStage.Dispatched);

        var scanner = new RecoveryBatchScanner(committer);
        var pass1 = await scanner.ScanAsync(anchors, null, RecoveryScanBudget.Of(2), default);
        Assert.Equal(2, pass1.QueriesThisPass);
        Assert.Equal(2, pass1.Cursor.NextIndex);
        Assert.False(pass1.Cursor.Complete);
        Assert.True(pass1.BudgetExhausted);
        Assert.Equal(2, pass1.Cursor.Snapshots.Count);

        var pass2 = await scanner.ScanAsync(anchors, pass1.Cursor, RecoveryScanBudget.Of(2), default);
        Assert.Equal(2, pass2.QueriesThisPass);
        Assert.Equal(4, pass2.Cursor.NextIndex);
        Assert.Equal(4, pass2.Cursor.Snapshots.Count);
        Assert.False(pass2.Cursor.Complete);

        var pass3 = await scanner.ScanAsync(anchors, pass2.Cursor, RecoveryScanBudget.Of(2), default);
        Assert.Equal(1, pass3.QueriesThisPass);
        Assert.Equal(5, pass3.Cursor.NextIndex);
        Assert.True(pass3.Cursor.Complete);
        Assert.Equal(5, pass3.Cursor.QueriesUsed);
        Assert.False(pass3.BudgetExhausted);

        // Resuming from a completed cursor is a no-op and does not read again.
        var noop = await scanner.ScanAsync(anchors, pass3.Cursor, RecoveryScanBudget.Of(2), default);
        Assert.Equal(0, noop.QueriesThisPass);
        Assert.True(noop.Cursor.Complete);
        Assert.Equal(5, noop.Cursor.Snapshots.Count);

        var ledger = RecoveryAdjudicator.Adjudicate(pass3.Cursor.Snapshots,
            W1C2Fixtures.Context(recheckBudget: 10));
        Assert.Equal(150_000, ledger.ConfirmedRows);
        Assert.Equal(RecoveryBatchOutcome.Unknown, ledger.Batches[0].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Verified, ledger.Batches[1].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Verified, ledger.Batches[2].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Verified, ledger.Batches[3].Outcome);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, ledger.Batches[4].Outcome);

        // The same ledger can be produced from the uninterrupted scan.
        var direct = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));
        Assert.Equal(ledger.ConfirmedRows, direct.ConfirmedRows);
        Assert.Equal(ledger.Batches.Select(b => b.Outcome), direct.Batches.Select(b => b.Outcome));
    }

    [Fact]
    public async Task RecheckBudgetIsSharedAcrossBatches_AndANonBudgetedBatchStopsAtManualReview()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var anchors = new[]
        {
            W1C2Fixtures.Anchor("lw_budget_1", ordinal: 0),
            W1C2Fixtures.Anchor("lw_budget_2", ordinal: 1)
        };
        foreach (var anchor in anchors)
        {
            await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
                W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"));
        }

        var ledger = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 1));
        Assert.Equal(RecoveryNextAction.Recheck, ledger.Batches[0].Decision.NextAction);
        Assert.Equal(RecoveryNextAction.ManualReview, ledger.Batches[1].Decision.NextAction);
        Assert.Equal("recheck_budget_exhausted", ledger.Batches[1].Decision.ReasonCode);
        Assert.True(ledger.Batches[1].Decision.ManualReviewRequired);
    }
}

/// <summary>Deterministic injected clock: no wall-clock dependence in recovery adjudication tests.</summary>
internal sealed class W1C2ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}