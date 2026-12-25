using LetheWake.Contracts;

namespace LetheWake.Core.Pipeline;

/// <summary>Join evidence from a PUT, an FE lookup and optional history without weakening known facts.</summary>
public static class LoadEvidence
{
    public const string Conflict = "load_evidence_conflict";

    /// <summary>
    /// Combines a prior observation with a later one. <see cref="LoadState.Pending"/> is provisional:
    /// it may carry placeholder counts and an UNKNOWN/timeout message. A pending observation therefore
    /// never replaces an already decided observation (Visible, Committed or Failed). In particular a
    /// confirmed Failed keeps its state and first error; a later timeout cannot erase it. Conflicting
    /// decided observations remain a conflict: the result is unresolved (<see cref="LoadState.Pending"/>)
    /// with <see cref="Conflict"/> as the message, and the prior evidence fields are retained.
    /// </summary>
    public static StreamLoadResult Combine(StreamLoadResult prior, StreamLoadResult latest)
    {
        if (prior.Label != latest.Label || prior.Message == Conflict || latest.Message == Conflict)
        {
            return AsConflict(prior);
        }

        var priorDecided = prior.State != LoadState.Pending;
        var latestDecided = latest.State != LoadState.Pending;

        // Pending, malformed or rejected duplicate requests may carry placeholder counts.
        if (!priorDecided)
        {
            return latest with { ExistingJobStatus = prior.ExistingJobStatus ?? latest.ExistingJobStatus };
        }

        // A later provisional observation can add no fact to an already decided one: keep it verbatim.
        // This includes Failed, which the previous implementation mistakenly let Pending overwrite.
        if (!latestDecided)
        {
            return prior;
        }

        if (prior.State == LoadState.Failed && latest.State == LoadState.Failed)
        {
            // Two definite failures: the first error stays the error; a later failure must not erase it.
            return prior with
            {
                Message = prior.Message ?? latest.Message,
                LoadedRows = prior.LoadedRows ?? latest.LoadedRows,
                FilteredRows = prior.FilteredRows ?? latest.FilteredRows,
                TotalRows = prior.TotalRows ?? latest.TotalRows,
                UnselectedRows = prior.UnselectedRows ?? latest.UnselectedRows,
                TargetTable = prior.TargetTable ?? latest.TargetTable,
                ExistingJobStatus = prior.ExistingJobStatus ?? latest.ExistingJobStatus,
                LoadBytes = Math.Max(prior.LoadBytes, latest.LoadBytes)
            };
        }

        if (prior.State == LoadState.Failed || latest.State == LoadState.Failed ||
            Different(prior.LoadedRows, latest.LoadedRows) || Different(prior.FilteredRows, latest.FilteredRows) ||
            Different(prior.TotalRows, latest.TotalRows) || Different(prior.UnselectedRows, latest.UnselectedRows) ||
            prior.TargetTable is not null && latest.TargetTable is not null && prior.TargetTable != latest.TargetTable)
        {
            return AsConflict(prior);
        }

        return latest with
        {
            Confirmation = prior.State == LoadState.Visible ? LoadState.Visible : latest.State,
            LoadedRows = latest.LoadedRows ?? prior.LoadedRows,
            FilteredRows = latest.FilteredRows ?? prior.FilteredRows,
            TotalRows = latest.TotalRows ?? prior.TotalRows,
            UnselectedRows = latest.UnselectedRows ?? prior.UnselectedRows,
            TargetTable = latest.TargetTable ?? prior.TargetTable,
            ExistingJobStatus = prior.ExistingJobStatus ?? latest.ExistingJobStatus,
            LoadBytes = Math.Max(prior.LoadBytes, latest.LoadBytes)
        };
    }

    private static StreamLoadResult AsConflict(StreamLoadResult prior) =>
        prior with { Confirmation = LoadState.Pending, Message = Conflict };

    private static bool Different(long? a, long? b) => a.HasValue && b.HasValue && a.Value != b.Value;
}