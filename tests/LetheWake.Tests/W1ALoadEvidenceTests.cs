using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using Xunit;
using K = LetheWake.Tests.W1AEvidenceTestKit;

namespace LetheWake.Tests;

/// <summary>
/// W1-02 (A) / T09: the evidence combiner never lets a provisional Pending/UNKNOWN observation erase an
/// already decided fact (Failed, Committed, Visible) or the first error. Conflicting decided evidence
/// stays an unresolved conflict and never becomes a success.
/// </summary>
public sealed class W1ALoadEvidenceTests
{
    [Fact]
    public void FailedThenPending_KeepsFailedStateAndFirstError()
    {
        var prior = Result(LoadState.Failed, message: "E-1101: label rejected");
        var latest = Result(LoadState.Pending, message: "load_state_timeout");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Failed, combined.State);
        Assert.Equal("E-1101: label rejected", combined.Message);
        Assert.Equal(prior, combined);
    }

    [Fact]
    public void FailedThenRepeatedPendingSteps_NeverDowngradeUntilAnActualConflict()
    {
        var failed = Result(LoadState.Failed, message: "E-1101: label rejected");
        var afterUnknown = LoadEvidence.Combine(failed, Result(LoadState.Pending, message: "UNKNOWN"));
        var afterTimeout = LoadEvidence.Combine(afterUnknown, Result(LoadState.Pending, message: "timeout"));
        var afterEmpty = LoadEvidence.Combine(afterTimeout, Result(LoadState.Pending));

        Assert.Equal(LoadState.Failed, afterEmpty.State);
        Assert.Equal("E-1101: label rejected", afterEmpty.Message);

        // A contradictory decisive answer is still a conflict (unresolved), never a success.
        var conflicted = LoadEvidence.Combine(afterEmpty, Result(LoadState.Visible, loaded: 10, filtered: 0));
        Assert.Equal(LoadState.Pending, conflicted.State);
        Assert.Equal(LoadEvidence.Conflict, conflicted.Message);
    }

    [Fact]
    public void FailedThenFailed_FirstErrorWins_AndLaterCountsFillOnlyMissingFields()
    {
        var prior = Result(LoadState.Failed, message: "E-1101: label rejected");
        var latest = Result(LoadState.Failed, loaded: 7, filtered: 1, message: "timeout");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Failed, combined.State);
        Assert.Equal("E-1101: label rejected", combined.Message);
        Assert.Equal(7, combined.LoadedRows);
        Assert.Equal(1, combined.FilteredRows);
    }

    [Fact]
    public void PendingThenFailed_AdoptsTheDecisiveFailure()
    {
        var prior = Result(LoadState.Pending, message: "unknown") with { ExistingJobStatus = "RUNNING" };
        var latest = Result(LoadState.Failed, message: "E-1101: label rejected");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Failed, combined.State);
        Assert.Equal("E-1101: label rejected", combined.Message);
        Assert.Equal("RUNNING", combined.ExistingJobStatus);
    }

    [Fact]
    public void VisibleThenPending_KeepsVisibleStateAndCounts()
    {
        var prior = Result(LoadState.Visible, loaded: 10, filtered: 0);
        var latest = Result(LoadState.Pending, loaded: 999, filtered: 1, message: "UNKNOWN");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Visible, combined.State);
        Assert.Equal(10, combined.LoadedRows);
        Assert.Equal(0, combined.FilteredRows);
        Assert.Equal(prior, combined);
    }

    [Fact]
    public void CommittedThenPending_KeepsCommittedStateAndCounts()
    {
        var prior = Result(LoadState.Committed, loaded: 10, filtered: 0, message: "publish timeout");
        var latest = Result(LoadState.Pending, loaded: 999, filtered: 1, message: "timeout");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Committed, combined.State);
        Assert.Equal(10, combined.LoadedRows);
        Assert.Equal("publish timeout", combined.Message);
    }

    [Fact]
    public void PendingPlaceholderCounts_DoNotSupplyCountsToAVisibleResult()
    {
        var prior = Result(LoadState.Pending, loaded: 2, filtered: 0, message: "UNKNOWN");
        var latest = Result(LoadState.Visible, loaded: null, filtered: null);

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Visible, combined.State);
        Assert.Null(combined.LoadedRows);
        Assert.Null(combined.FilteredRows);
    }

    [Fact]
    public void CommittedThenVisible_MergesToVisible_RetainingTheKnownCounters()
    {
        var prior = Result(LoadState.Committed, loaded: 10, filtered: 0, message: "publish timeout");
        var latest = Result(LoadState.Visible, loaded: null, filtered: null);

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Visible, combined.State);
        Assert.Equal(10, combined.LoadedRows);
        Assert.Equal(0, combined.FilteredRows);
    }

    [Fact]
    public void VisibleThenCommitted_StaysVisible()
    {
        var prior = Result(LoadState.Visible, loaded: 10, filtered: 0);
        var latest = Result(LoadState.Committed, loaded: null, filtered: null);

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Visible, combined.State);
        Assert.Equal(10, combined.LoadedRows);
    }

    [Fact]
    public void ConflictingDecidedCounts_BecomePendingConflict_AndKeepThePriorRows()
    {
        var prior = Result(LoadState.Visible, loaded: 10, filtered: 0);
        var latest = Result(LoadState.Visible, loaded: 11, filtered: 0);

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Pending, combined.State);
        Assert.Equal(LoadEvidence.Conflict, combined.Message);
        Assert.Equal(10, combined.LoadedRows);
        Assert.Equal(0, combined.FilteredRows);
    }

    [Fact]
    public void ConflictingDecidedEvidence_DoesNotLoseADecidedFailure()
    {
        var failed = Result(LoadState.Failed, message: "E-1101: label rejected");
        var visible = Result(LoadState.Visible, loaded: 10, filtered: 0);

        Assert.Equal(LoadState.Pending, LoadEvidence.Combine(failed, visible).State);
        Assert.Equal(LoadEvidence.Conflict, LoadEvidence.Combine(failed, visible).Message);
        Assert.Equal(LoadState.Pending, LoadEvidence.Combine(visible, failed).State);
        Assert.Equal(LoadEvidence.Conflict, LoadEvidence.Combine(visible, failed).Message);
    }

    [Fact]
    public void DifferentLabel_IsConflictPending()
    {
        var prior = Result(LoadState.Visible, loaded: 10);
        var latest = Result(LoadState.Visible, loaded: 10, label: "lw_other_label");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Pending, combined.State);
        Assert.Equal(LoadEvidence.Conflict, combined.Message);
    }

    [Fact]
    public void DifferentTargetTable_IsConflictPending()
    {
        var prior = Result(LoadState.Visible, loaded: 10, targetTable: "ods_a");
        var latest = Result(LoadState.Visible, loaded: 10, targetTable: "ods_b");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Pending, combined.State);
        Assert.Equal(LoadEvidence.Conflict, combined.Message);
    }

    [Fact]
    public void EitherSideAlreadyFlaggedConflict_StaysConflict()
    {
        var flagged = Result(LoadState.Visible, loaded: 10) with { Message = LoadEvidence.Conflict };
        var visible = Result(LoadState.Visible, loaded: 10);

        Assert.Equal(LoadEvidence.Conflict, LoadEvidence.Combine(flagged, visible).Message);
        Assert.Equal(LoadState.Pending, LoadEvidence.Combine(flagged, visible).State);
        Assert.Equal(LoadEvidence.Conflict, LoadEvidence.Combine(visible, flagged).Message);
    }

    [Fact]
    public void PendingThenPending_AdoptsLatestButKeepsTheExistingJobStatus()
    {
        var prior = Result(LoadState.Pending, message: "unknown") with { ExistingJobStatus = "RUNNING" };
        var latest = Result(LoadState.Pending, message: "timeout");

        var combined = LoadEvidence.Combine(prior, latest);

        Assert.Equal(LoadState.Pending, combined.State);
        Assert.Equal("timeout", combined.Message);
        Assert.Equal("RUNNING", combined.ExistingJobStatus);
    }

    [Fact]
    public void ZeroCounts_AreRealObservations_AndAreNotReplacedByMissingValues()
    {
        var visible = Result(LoadState.Visible, loaded: 0, filtered: 0);
        var combined = LoadEvidence.Combine(visible, Result(LoadState.Pending, loaded: 5, filtered: 5));
        Assert.Equal(LoadState.Visible, combined.State);
        Assert.Equal(0, combined.LoadedRows);
        Assert.Equal(0, combined.FilteredRows);

        var committed = Result(LoadState.Committed, loaded: 0, filtered: 0);
        var merged = LoadEvidence.Combine(committed, Result(LoadState.Visible, loaded: null, filtered: null));
        Assert.Equal(LoadState.Visible, merged.State);
        Assert.Equal(0, merged.LoadedRows);
        Assert.Equal(0, merged.FilteredRows);
    }

    private static StreamLoadResult Result(
        LoadState state,
        long? loaded = null,
        long? filtered = null,
        string? message = null,
        string label = K.Label,
        string? targetTable = null) =>
        new(label, state.ToString().ToUpperInvariant(), loaded, filtered, 0, message, state, TargetTable: targetTable);
}
