using LetheWake.Contracts;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Shared assertions for the blind scenario evidence (kept separate from the runner).</summary>
internal static class W1Fix03QAsserts
{
    public static void AssertInRun(W1Fix03QRunResult run)
    {
        var note = W1Fix03QEvidence.Note(run);
        var spec = run.Spec;
        var stream = run.Stream;

        Assert.Equal(2, run.Source.ProbeCount);
        Assert.Equal(2, run.Source.FullSplitReads);
        Assert.Equal(0, run.Source.IncrementalReads);
        Assert.Equal(0, run.Source.AckCount);
        Assert.Equal(3, run.Sink.StreamLoads.Count);
        Assert.Equal(3, run.Log.Count("put"));
        Assert.Equal(2, run.Log.Count("probe"));
        Assert.Equal(0, run.Log.Count("ack"));
        Assert.Equal("probe", run.Log.Snapshot()[0]);
        Assert.True(run.Log.FirstIndex("probe") < run.Log.FirstIndex("put"), note);
        Assert.True(run.Log.LastIndex("probe") > run.Log.LastIndex("put"), note);

        if (spec.ExpectSuccess)
        {
            Assert.True(run.Report.Succeeded, note);
            Assert.True(string.IsNullOrEmpty(run.Report.ErrorMessage), note);
            Assert.Equal(stream.Anchor, run.Watermark?.LastSequence);
            Assert.Null(run.Watermark?.ObservedMinSequence);
            Assert.Null(run.Watermark?.ObservedMaxSequence);
            Assert.Null(run.Watermark?.ObservedRowCount);
            Assert.NotNull(run.RawCheckpointJson);
            Assert.DoesNotContain("ObservedMinSequence", run.RawCheckpointJson!, StringComparison.Ordinal);
            Assert.DoesNotContain("ObservedMaxSequence", run.RawCheckpointJson!, StringComparison.Ordinal);
            Assert.DoesNotContain("ObservedRowCount", run.RawCheckpointJson!, StringComparison.Ordinal);
            Assert.Empty(run.OpenBatches);
            Assert.Empty(run.Pending);
            Assert.Single(run.Sink.RefreshedMvs);
            Assert.Equal(stream.MvName, run.Sink.RefreshedMvs[0]);
            Assert.Equal(1, run.Log.Count("refresh"));
            Assert.True(run.Log.Count("progress:committed") > 0, note);
            Assert.Equal(0, run.Log.Count("ack"));
            return;
        }

        Assert.False(run.Report.Succeeded, note);
        Assert.False(string.IsNullOrWhiteSpace(spec.ExpectedBlocker), note);
        Assert.Contains(spec.ExpectedBlocker!, run.Report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(stream.Anchor, run.OpenBatches.Select(batch => batch.Boundary?.LastSequence).Distinct().Single());
        Assert.Equal(3, run.OpenBatches.Count);
        Assert.Empty(run.Sink.RefreshedMvs);
        Assert.Empty(run.Sink.ReplacedPartitions);
        Assert.Empty(run.Pending);
        Assert.Equal(0, run.Log.Count("refresh"));
        Assert.Equal(0, run.Log.Count("progress:committed"));

        if (spec.Prior)
        {
            Assert.Equal(stream.Anchor, run.Watermark?.LastSequence);
        }
        else
        {
            Assert.Null(run.Watermark);
        }

        Assert.Null(run.Watermark?.ObservedMinSequence);
        Assert.Null(run.Watermark?.ObservedMaxSequence);
        Assert.Null(run.Watermark?.ObservedRowCount);
        Assert.All(run.OpenBatches, batch =>
        {
            Assert.Equal(BatchStage.Verified, batch.Stage);
            Assert.NotNull(batch.Receipt);
            Assert.Equal(stream.Anchor, batch.Boundary?.LastSequence);
            Assert.Equal(spec.Before.MinSequence, batch.Boundary?.ObservedMinSequence);
            Assert.Equal(spec.Before.MaxSequence, batch.Boundary?.ObservedMaxSequence);
            Assert.Equal(spec.Before.RowCount, batch.Boundary?.ObservedRowCount);
        });
        Assert.Equal(
            run.Sink.StreamLoads.Select(load => load.Label).OrderBy(label => label, StringComparer.Ordinal).ToArray(),
            run.OpenBatches.Select(batch => batch.Label).OrderBy(label => label, StringComparer.Ordinal).ToArray());
    }

    public static void AssertResumeBlockedNoNewEffects(
        W1Fix03QRunResult run,
        string expectedBlocker,
        long? expectedSavedLastSequence)
    {
        var note = W1Fix03QEvidence.Note(run);
        Assert.False(run.Report.Succeeded, note);
        Assert.Contains(expectedBlocker, run.Report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, run.Source.ProbeCount);
        Assert.Equal(0, run.Source.FullSplitReads);
        Assert.Equal(0, run.Source.IncrementalReads);
        Assert.Equal(0, run.Source.AckCount);
        Assert.Equal(0, run.Sink.StreamLoads.Count);
        Assert.Equal(3, run.OpenBatches.Count);
        Assert.Empty(run.Sink.RefreshedMvs);
        Assert.Empty(run.Sink.ReplacedPartitions);
        Assert.Empty(run.Pending);
        Assert.Equal(0, run.Log.Count("put"));
        Assert.Equal(0, run.Log.Count("refresh"));
        Assert.Equal(0, run.Log.Count("ack"));
        Assert.Equal(0, run.Log.Count("progress:committed"));
        Assert.Equal(expectedSavedLastSequence, run.Watermark?.LastSequence);
        Assert.Null(run.Watermark?.ObservedMinSequence);
        Assert.Null(run.Watermark?.ObservedMaxSequence);
        Assert.Null(run.Watermark?.ObservedRowCount);
        Assert.All(run.OpenBatches, batch =>
        {
            Assert.Equal(BatchStage.Verified, batch.Stage);
            Assert.NotNull(batch.Receipt);
        });
    }

    public static void AssertRecoveredCommitWithoutResend(
        W1Fix03QRunResult run,
        W1Fix03QStream stream)
    {
        var note = W1Fix03QEvidence.Note(run);
        Assert.True(run.Report.Succeeded, note);
        Assert.True(string.IsNullOrEmpty(run.Report.ErrorMessage), note);
        Assert.Equal(2, run.Source.ProbeCount);
        Assert.Equal(0, run.Sink.StreamLoads.Count);
        Assert.Equal(0, run.Log.Count("put"));
        Assert.Equal(0, run.Source.AckCount);
        Assert.Equal(0, run.Log.Count("ack"));
        Assert.Empty(run.OpenBatches);
        Assert.Empty(run.Pending);
        Assert.Equal(stream.Anchor, run.Watermark?.LastSequence);
        Assert.Null(run.Watermark?.ObservedMinSequence);
        Assert.Null(run.Watermark?.ObservedMaxSequence);
        Assert.Null(run.Watermark?.ObservedRowCount);
        Assert.NotNull(run.RawCheckpointJson);
        Assert.DoesNotContain("ObservedMinSequence", run.RawCheckpointJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("ObservedMaxSequence", run.RawCheckpointJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("ObservedRowCount", run.RawCheckpointJson!, StringComparison.Ordinal);
        Assert.Contains(stream.MvName, run.Sink.RefreshedMvs);
        Assert.True(run.Log.Count("progress:committed") > 0, note);
    }
}
