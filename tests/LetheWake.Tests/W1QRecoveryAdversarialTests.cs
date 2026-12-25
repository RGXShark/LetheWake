using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 08-Q independent recovery adversarial probes: F3 five-batch row ledger, explicit prohibitions and
/// unknown prohibition bits, and 401/403 state-query denial (must not become a write failure).
/// </summary>
public sealed class W1QRecoveryAdversarialTests
{
    [Fact]
    public async Task W1Q_F3_FiveBatch_150000_Then_200000_UnknownStillBlocksWatermark_RepeatDoesNotDoubleCount()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var anchors = Enumerable.Range(0, 5)
            .Select(i => W1C2Fixtures.Anchor($"lw_w1q_f3_{i + 1:D2}", expectedRows: 50_000, ordinal: i))
            .ToArray();

        for (var i = 0; i < 3; i++)
        {
            var verified = W1C2Fixtures.Evidence(anchors[i], stage: BatchEvidenceStage.Verified,
                remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: $"26{i + 1}");
            await W1C2Fixtures.CommitAppliedAsync(committer, anchors[i], verified,
                BatchStage.Verified, expectedVersion: 0, observationId: "w1q-v1");
        }

        // 4th: VISIBLE receipt but missing row counts (null is not 0).
        var visibleNoCounts = W1C2Fixtures.Evidence(anchors[3], stage: BatchEvidenceStage.Observed,
            remote: "VISIBLE", rows: null, transactionId: "264");
        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[3], visibleNoCounts,
            BatchStage.Dispatched, expectedVersion: 0, observationId: "w1q-visible-nocounts");

        // 5th: UNKNOWN (no evidence at all).
        var unknown = W1C2Fixtures.Evidence(anchors[4], stage: BatchEvidenceStage.Observed,
            remote: "UNKNOWN", rows: null);
        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[4], unknown,
            BatchStage.Dispatched, expectedVersion: 0, observationId: "w1q-unknown");

        var ledger = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));
        Assert.Equal(150_000, ledger.ConfirmedRows);
        Assert.Equal(100_000, ledger.OutstandingRows);
        Assert.Equal(2, ledger.UnresolvedCount);
        Assert.False(ledger.Clear);
        Assert.False(ledger.MayAdvanceWatermark);
        Assert.False(ledger.MayAcknowledgeSourceLog);
        Assert.False(ledger.MayPurgeSourceLog);
        Assert.False(ledger.MayRefreshDownstream);
        Assert.False(ledger.MayReplaceTargetPartition);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing, ledger.Batches[3].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Unknown, ledger.Batches[4].Outcome);
        Assert.Equal(RecoveryNextAction.Recheck, ledger.Batches[3].Decision.NextAction);
        Assert.Equal(RecoveryNextAction.Recheck, ledger.Batches[4].Decision.NextAction);

        // Repeat scans without new evidence: always 150,000, never 300,000 / 450,000.
        for (var repeat = 0; repeat < 3; repeat++)
        {
            Assert.Equal(150_000, (await W1C2Fixtures.ReviewAsync(committer, anchors)).ConfirmedRows);
        }

        // Supply the missing counts for the 4th batch only: 150,000 -> 200,000, 5th still UNKNOWN.
        var counts = W1C2Fixtures.Evidence(anchors[3], stage: BatchEvidenceStage.Observed,
            remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts(), transactionId: "264");
        await W1C2Fixtures.CommitAppliedAsync(committer, anchors[3], counts,
            BatchStage.Dispatched, expectedVersion: 1, observationId: "w1q-visible-counts");

        var afterCounts = await W1C2Fixtures.ReviewAsync(committer, anchors, W1C2Fixtures.Context(recheckBudget: 10));
        Assert.Equal(200_000, afterCounts.ConfirmedRows);
        Assert.Equal(RecoveryBatchOutcome.Verified, afterCounts.Batches[3].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Unknown, afterCounts.Batches[4].Outcome);
        Assert.False(afterCounts.Clear);
        Assert.Equal(1, afterCounts.UnresolvedCount);
        Assert.False(afterCounts.MayAdvanceWatermark);
        Assert.Equal(200_000, (await W1C2Fixtures.ReviewAsync(committer, anchors)).ConfirmedRows);
        Assert.Equal(200_000, (await W1C2Fixtures.ReviewAsync(committer, anchors)).ConfirmedRows);
    }

    [Fact]
    public async Task W1Q_ExplicitProhibitions_WinOverDecisionAction_AndUnknownBitsBlock()
    {
        var anchor = W1C2Fixtures.Anchor("lw_w1q_prohibit", expectedRows: 50_000);
        var committer = new InMemoryBatchEvidenceCommitter();
        var evidence = W1C2Fixtures.Evidence(anchor, stage: BatchEvidenceStage.Verified, remote: "VISIBLE",
            rows: W1C2Fixtures.VerifiedCounts());
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor, evidence, BatchStage.Verified,
            expectedVersion: 0, observationId: "w1q-prohibit-first");
        var state = await committer.ReadStateAsync(anchor.Stream, default);
        Assert.NotNull(state);

        var cases = new[]
        {
            (Prohibition: RecoveryProhibition.Resend, Action: RecoveryNextAction.SendOriginal),
            (Prohibition: RecoveryProhibition.AdvanceWatermark, Action: RecoveryNextAction.CommitProgress),
            (Prohibition: (RecoveryProhibition)(1 << 20), Action: RecoveryNextAction.SendOriginal)
        };
        foreach (var c in cases)
        {
            var decision = new RecoveryDecision
            {
                NextAction = c.Action,
                ReasonCode = "w1q_probe",
                Prohibitions = c.Prohibition,
                EvidenceVersion = state!.Version
            };
            var bound = BoundRecoveryDecision.FromState(state, decision);
            Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(bound, anchor.Stream, state, c.Action),
                $"prohibition={c.Prohibition} action={c.Action} must not be authorised");

            // Control: the same action/version without the prohibition IS authorised (so the denial is
            // caused by the explicit prohibition, not by an unrelated binding mismatch).
            var allowed = BoundRecoveryDecision.FromState(state, decision with { Prohibitions = RecoveryProhibition.None });
            Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(allowed, anchor.Stream, state, c.Action));
        }

        // A stale EvidenceVersion must never authorise the action either.
        var stale = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress,
            ReasonCode = "w1q_stale",
            EvidenceVersion = state!.Version - 1
        };
        Assert.Throws<ArgumentException>(() => BoundRecoveryDecision.FromState(state, stale));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task W1Q_Query401Or403_StaysAnAmbiguousQueryDenial_NotAWriteFailure(int status)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(status, "{}"));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl), "w1q-batch", default);

        Assert.Equal(status, outcome.HttpStatus);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State); // not Failed, not Aborted
        Assert.NotEqual(LoadState.Failed, outcome.Receipt.State);
        Assert.Equal("load_state_query_unauthorized", outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Equal(0, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "GET"));
        var error = Assert.Single(diagnostics.Events, e => e.ErrorCode == "load_state_query_unauthorized");
        Assert.Equal(status == 401 ? DiagnosticErrorCategory.Authentication : DiagnosticErrorCategory.Permission,
            error.ErrorCategory);
    }
}