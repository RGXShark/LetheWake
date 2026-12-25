using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>T24/T25 source-watermark adjudication and the 08a controlled-recovery preview.</summary>
public sealed class W1C2WatermarkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DgTime_ObservedAheadOfBoundary_StallsAndLeavesThePreviousWatermarkUntouched()
    {
        var previous = Now.AddHours(-1);
        var boundary = Now.AddSeconds(-60);
        var facts = new SourceTimeFacts
        {
            PreviousWatermark = previous,
            ObservedMax = Now.AddSeconds(-30), // inside "now" but after the DG visibility boundary
            SafeVisibilityBoundary = boundary,
            NowUtc = Now,
            ReplicationDelay = TimeSpan.FromSeconds(300),
            LookbackSeconds = 120
        };

        var decision = SourceWatermarkAdjudicator.DecideTime(facts);

        Assert.Equal(SourceWatermarkAction.Stall, decision.Action);
        Assert.Equal("source_time_ahead_of_boundary", decision.ReasonCode);
        Assert.Equal(previous, decision.NextWatermark);
        Assert.Equal(boundary, decision.EffectiveBoundary);
        Assert.False(decision.MayAdvance);
        Assert.True(decision.RecheckRequired);
        Assert.Equal(RecoveryNextAction.Recheck, decision.NextAction);
        Assert.NotNull(decision.RecheckAfterUtc);
    }

    [Fact]
    public void DgTime_FutureValue_IsRejectedAndNeverPollutesTheWatermark()
    {
        var previous = Now.AddHours(-1);
        var decision = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            PreviousWatermark = previous,
            ObservedMax = Now.AddDays(2),
            SafeVisibilityBoundary = Now,
            NowUtc = Now,
            LookbackSeconds = 120
        });

        Assert.Equal(SourceWatermarkAction.Stall, decision.Action);
        Assert.Equal("source_time_in_future", decision.ReasonCode);
        Assert.Equal(previous, decision.NextWatermark);
        Assert.False(decision.MayAdvance);
    }

    [Fact]
    public void DgTime_ReplicationDelayShrinksTheBoundary_AndVisibleValuesAdvance()
    {
        var boundaryWithoutExplicitDgBoundary = Now.AddSeconds(-300);
        var late = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            ObservedMax = Now.AddSeconds(-200),
            NowUtc = Now,
            ReplicationDelay = TimeSpan.FromSeconds(300),
            LookbackSeconds = 120
        });
        Assert.Equal(SourceWatermarkAction.Stall, late.Action);
        Assert.Equal("source_time_ahead_of_boundary", late.ReasonCode);
        Assert.Equal(boundaryWithoutExplicitDgBoundary, late.EffectiveBoundary);
        Assert.Null(late.NextWatermark);

        var safeObserved = Now.AddSeconds(-400);
        var safe = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            ObservedMax = safeObserved,
            NowUtc = Now,
            ReplicationDelay = TimeSpan.FromSeconds(300),
            LookbackSeconds = 120
        });
        Assert.Equal(SourceWatermarkAction.Advance, safe.Action);
        Assert.Equal(safeObserved, safe.NextWatermark);
        Assert.Equal(safeObserved.AddSeconds(-120), safe.NextReadSince);
    }

    [Fact]
    public void DgTime_NormalAdvance_HonoursLookbackAndInitialFloor()
    {
        var observed = Now.AddMinutes(-10);
        var decision = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            PreviousWatermark = Now.AddHours(-1),
            ObservedMax = observed,
            SafeVisibilityBoundary = Now,
            NowUtc = Now,
            LookbackSeconds = 120,
            InitialFloor = Now.AddMinutes(-30)
        });

        Assert.Equal(SourceWatermarkAction.Advance, decision.Action);
        Assert.Equal("source_time_visible", decision.ReasonCode);
        Assert.Equal(observed, decision.NextWatermark);
        Assert.Equal(observed.AddSeconds(-120), decision.NextReadSince);

        var floor = observed.AddSeconds(-30);
        var floored = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            ObservedMax = observed,
            SafeVisibilityBoundary = Now,
            NowUtc = Now,
            LookbackSeconds = 120,
            InitialFloor = floor
        });
        Assert.Equal(floor, floored.NextReadSince);

        var unchanged = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            PreviousWatermark = observed,
            ObservedMax = observed,
            SafeVisibilityBoundary = Now,
            NowUtc = Now
        });
        Assert.Equal(SourceWatermarkAction.Hold, unchanged.Action);
        Assert.Equal("watermark_unchanged", unchanged.ReasonCode);
    }

    [Fact]
    public void DgTime_MissingRequiredBoundary_StallsWithARecheckExit()
    {
        var decision = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            PreviousWatermark = Now.AddHours(-1),
            ObservedMax = Now.AddMinutes(-10),
            SafeVisibilityBoundary = null,
            BoundaryRequired = true,
            NowUtc = Now
        });

        Assert.Equal(SourceWatermarkAction.Stall, decision.Action);
        Assert.Equal("source_boundary_unavailable", decision.ReasonCode);
        Assert.Equal(Now.AddHours(-1), decision.NextWatermark);
        Assert.True(decision.RecheckRequired);
        Assert.Equal(RecoveryNextAction.Recheck, decision.NextAction);
    }

    [Fact]
    public async Task WatermarkAdvance_AlsoNeedsAClearBatchLedger()
    {
        var anchor = W1C2Fixtures.Anchor("lw_gate");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"));
        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);

        var time = SourceWatermarkAdjudicator.DecideTime(new SourceTimeFacts
        {
            ObservedMax = Now.AddMinutes(-10),
            SafeVisibilityBoundary = Now,
            NowUtc = Now
        });
        Assert.True(time.MayAdvance);
        Assert.False(SourceWatermarkAdjudicator.MayAdvance(ledger, time));

        var mlog = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = 100,
            LastAppliedSequence = null,
            FirstObservedSequence = 101,
            LastContiguousSequence = 105,
            MaxObservedSequence = 105,
            SafeBoundarySequence = 105,
            WindowComplete = true,
            RowsObserved = 5,
            NowUtc = Now
        });
        Assert.True(mlog.MayAdvance);
        Assert.False(SourceWatermarkAdjudicator.MayAdvance(ledger, mlog));
        Assert.False(ledger.MayAcknowledgeSourceLog);

        // With a clear ledger the same decisions may advance.
        var clearCommitter = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(clearCommitter, anchor, W1C2Fixtures.Evidence(anchor,
            stage: BatchEvidenceStage.Verified, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts()),
            BatchStage.Verified);
        var clear = await W1C2Fixtures.ReviewAsync(clearCommitter, [anchor]);
        Assert.True(SourceWatermarkAdjudicator.MayAdvance(clear, time));
        Assert.True(SourceWatermarkAdjudicator.MayAdvance(clear, mlog));
    }

    [Fact]
    public void Mlog_NonZeroStart_ContiguousWindowAdvancesFromTheConfiguredStart()
    {
        var decision = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = 5000, // never assume sequence starts at 1
            LastAppliedSequence = null,
            FirstObservedSequence = 5001,
            LastContiguousSequence = 5005,
            MaxObservedSequence = 5005,
            SafeBoundarySequence = 5005,
            WindowComplete = true,
            RowsObserved = 5,
            NowUtc = Now
        });

        Assert.Equal(SourceWatermarkAction.Advance, decision.Action);
        Assert.Equal("mlog_contiguous_advanced", decision.ReasonCode);
        Assert.Equal(5000, decision.BaseSequence);
        Assert.Equal(5005, decision.NextSequence);
        Assert.True(decision.MayAdvance);
        Assert.True(decision.MayAcknowledgeSourceLog);
        Assert.True(decision.MayPurgeSourceLog);
        Assert.Equal(RecoveryNextAction.CommitProgress, decision.NextAction);
    }

    [Fact]
    public void Mlog_HoleDoesNotSkipToMaxObservedSequence()
    {
        var decision = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = 5000,
            LastAppliedSequence = 5004,
            FirstObservedSequence = 5005,
            LastContiguousSequence = 5006,
            MaxObservedSequence = 5010, // sequences 5007..5009 are missing
            SafeBoundarySequence = 5010,
            WindowComplete = true,
            RowsObserved = 7,
            NowUtc = Now
        });

        Assert.Equal(SourceWatermarkAction.Stall, decision.Action);
        Assert.Equal("mlog_sequence_gap", decision.ReasonCode);
        Assert.Equal(5007, decision.FirstHoleSequence);
        Assert.Null(decision.NextSequence);
        Assert.False(decision.MayAdvance);
        Assert.False(decision.MayAcknowledgeSourceLog);
        Assert.False(decision.MayPurgeSourceLog);
        Assert.True(decision.RecheckRequired);
        Assert.False(decision.ManualReviewRequired);
        Assert.Equal(RecoveryNextAction.Recheck, decision.NextAction);
    }

    [Fact]
    public void Mlog_PersistentHoleStopsForManualReview_AndMissingBoundaryStallsWithRecheck()
    {
        var persistent = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = 5000,
            LastAppliedSequence = 5004,
            FirstObservedSequence = 5005,
            LastContiguousSequence = 5006,
            MaxObservedSequence = 5010,
            SafeBoundarySequence = 5010,
            PersistentHole = true,
            RowsObserved = 7,
            NowUtc = Now
        });
        Assert.Equal(SourceWatermarkAction.Stall, persistent.Action);
        Assert.Equal("mlog_sequence_gap_persistent", persistent.ReasonCode);
        Assert.True(persistent.ManualReviewRequired);
        Assert.False(persistent.RecheckRequired);
        Assert.Equal(RecoveryNextAction.ManualReview, persistent.NextAction);
        Assert.Equal(5007, persistent.FirstHoleSequence);

        var noBoundary = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = 5000,
            LastAppliedSequence = 5004,
            FirstObservedSequence = 5005,
            LastContiguousSequence = 5006,
            MaxObservedSequence = 5006,
            SafeBoundarySequence = null,
            WindowComplete = true,
            RowsObserved = 2,
            NowUtc = Now
        });
        Assert.Equal(SourceWatermarkAction.Stall, noBoundary.Action);
        Assert.Equal("mlog_boundary_unavailable", noBoundary.ReasonCode);
        Assert.True(noBoundary.RecheckRequired);
        Assert.Equal(RecoveryNextAction.Recheck, noBoundary.NextAction);
        Assert.Equal(5004, noBoundary.BaseSequence);
        Assert.Null(noBoundary.NextSequence);
    }

    [Fact]
    public void Mlog_NoRowsHolds_AndMissingInitialSequenceNeedsManualReview()
    {
        var noRows = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = 5000,
            LastAppliedSequence = 5000,
            SafeBoundarySequence = 5000,
            WindowComplete = true,
            RowsObserved = 0,
            NowUtc = Now
        });
        Assert.Equal(SourceWatermarkAction.Hold, noRows.Action);
        Assert.Equal("mlog_no_rows", noRows.ReasonCode);
        Assert.False(noRows.MayAdvance);

        var noStart = SourceWatermarkAdjudicator.DecideMlog(new MlogWindowFacts
        {
            InitialSequence = null,
            LastAppliedSequence = null,
            SafeBoundarySequence = 10,
            RowsObserved = 1,
            NowUtc = Now
        });
        Assert.Equal(SourceWatermarkAction.Stall, noStart.Action);
        Assert.Equal("mlog_initial_sequence_required", noStart.ReasonCode);
        Assert.True(noStart.ManualReviewRequired);
        Assert.Equal(RecoveryNextAction.ManualReview, noStart.NextAction);
    }

    [Fact]
    public async Task ReplacementPreview_WithUncertainBatches_IsBlockedAndNeverSwitches()
    {
        var anchor = W1C2Fixtures.Anchor("lw_08a_blocked");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"));
        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);

        var preview = RecoveryReplacementPlanner.Preview(ledger, new RecoveryReplacementScope
        {
            ReplacementRunId = "replacement-1",
            OldWritersIsolated = true,
            SourceBoundaryProven = true,
            TargetIdentityProven = true,
            AffectedPartitions = [new DateOnly(2026, 12, 19)],
            TargetTable = "ods_w1c2_table"
        });

        Assert.False(preview.PreviewReady);
        Assert.Equal(RecoveryNextAction.ManualReview, preview.NextAction);
        Assert.Equal("controlled_recovery_blocked", preview.ReasonCode);
        Assert.False(preview.ExecutedAnySwitch);
        Assert.Contains(preview.StopReasons, reason => reason.StartsWith("unresolved_batch:", StringComparison.Ordinal));
        Assert.Empty(preview.PreviewSteps);
        Assert.True(preview.Decision.ManualReviewRequired);
        Assert.Equal(RecoveryReplacementPlanner.PreviewProhibitions, preview.Prohibitions);
        Assert.True((preview.Prohibitions & RecoveryProhibition.ReplaceTargetPartition) != 0);
        Assert.True((preview.Prohibitions & RecoveryProhibition.Resend) != 0);
        Assert.True((preview.Prohibitions & RecoveryProhibition.AdvanceWatermark) != 0);
        Assert.True((preview.Prohibitions & RecoveryProhibition.ForceSuccess) != 0);
        Assert.Equal("stopped_uncertain_work_no_switch", preview.StopPoint);
    }

    [Fact]
    public async Task ReplacementPreview_WhenResolved_IsOnlyARecoverRoutePreview_WithEverySideEffectStillProhibited()
    {
        var anchor = W1C2Fixtures.Anchor("lw_08a_ready", expectedRows: 50_000);
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor, W1C2Fixtures.Evidence(anchor,
            stage: BatchEvidenceStage.Verified, remote: "VISIBLE", rows: W1C2Fixtures.VerifiedCounts()),
            BatchStage.Verified);
        var ledger = await W1C2Fixtures.ReviewAsync(committer, [anchor]);
        Assert.True(ledger.Clear);

        var preview = RecoveryReplacementPlanner.Preview(ledger, new RecoveryReplacementScope
        {
            ReplacementRunId = "replacement-2",
            OldWritersIsolated = true,
            SourceBoundaryProven = true,
            TargetIdentityProven = true,
            AffectedPartitions = [new DateOnly(2026, 12, 19), new DateOnly(2026, 12, 20)],
            TargetTable = "ods_w1c2_table"
        });

        Assert.True(preview.PreviewReady);
        Assert.Equal(RecoveryNextAction.Recover, preview.NextAction);
        Assert.Equal(RecoveryNextAction.Recover, preview.Decision.NextAction);
        Assert.Equal("controlled_recovery_preview_ready", preview.ReasonCode);
        Assert.Equal(RecoveryReplacementPlanner.StandardSteps, preview.PreviewSteps);
        Assert.NotEmpty(preview.PreviewSteps);
        Assert.Equal("preview_only_before_any_target_switch", preview.StopPoint);
        Assert.False(preview.ExecutedAnySwitch);
        Assert.Contains(anchor.Label, preview.AffectedLabels);
        Assert.Equal(["2026-12-19", "2026-12-20"], preview.AffectedPartitions);

        // The route is a preview only: every write/resend side effect is still explicitly forbidden.
        Assert.Equal(RecoveryReplacementPlanner.PreviewProhibitions, preview.Prohibitions);
        Assert.Equal(RecoveryReplacementPlanner.PreviewProhibitions, preview.Decision.Prohibitions);
        foreach (var flag in new[]
                 {
                     RecoveryProhibition.Resend, RecoveryProhibition.AdvanceWatermark,
                     RecoveryProhibition.AcknowledgeSourceLog, RecoveryProhibition.PurgeSourceLog,
                     RecoveryProhibition.RefreshDownstream, RecoveryProhibition.ReplaceTargetPartition,
                     RecoveryProhibition.ForceSuccess
                 })
        {
            Assert.True((preview.Prohibitions & flag) != 0, $"{flag} must remain explicitly prohibited");
        }

        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.Recover, preview.Prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.SendOriginal, preview.Prohibitions));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.CommitProgress, preview.Prohibitions));

        // Even a clear ledger is not enough when isolation/boundary proof is missing.
        var unproven = RecoveryReplacementPlanner.Preview(ledger, new RecoveryReplacementScope
        {
            OldWritersIsolated = false,
            SourceBoundaryProven = true,
            TargetIdentityProven = true
        });
        Assert.False(unproven.PreviewReady);
        Assert.Equal("controlled_recovery_blocked", unproven.ReasonCode);
        Assert.Contains("old_writers_not_isolated", unproven.StopReasons);
        Assert.Equal(RecoveryNextAction.ManualReview, unproven.NextAction);
    }
}