using LetheWake.Contracts;

namespace LetheWake.Core.Pipeline;

/// <summary>Join evidence from a PUT, an FE lookup and optional history without weakening known facts.</summary>
public static class LoadEvidence
{
    public const string Conflict = "load_evidence_conflict";

    public static StreamLoadResult Combine(StreamLoadResult prior, StreamLoadResult latest)
    {
        var knownBefore = prior.State is LoadState.Visible or LoadState.Committed;
        var knownNow = latest.State is LoadState.Visible or LoadState.Committed;
        if (prior.Label != latest.Label || prior.Message == Conflict || latest.Message == Conflict ||
            knownBefore && latest.State == LoadState.Failed || knownNow && prior.State == LoadState.Failed ||
            (knownBefore && knownNow &&
             (Different(prior.LoadedRows, latest.LoadedRows) || Different(prior.FilteredRows, latest.FilteredRows) ||
              Different(prior.TotalRows, latest.TotalRows) || Different(prior.UnselectedRows, latest.UnselectedRows) ||
              prior.TargetTable is not null && latest.TargetTable is not null && prior.TargetTable != latest.TargetTable)))
        {
            return prior with { Confirmation = LoadState.Pending, Message = Conflict };
        }

        // Pending, malformed or rejected duplicate requests may carry placeholder counts.
        if (!knownBefore) return latest with { ExistingJobStatus = prior.ExistingJobStatus ?? latest.ExistingJobStatus };
        if (!knownNow) return prior;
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

    private static bool Different(long? a, long? b) => a.HasValue && b.HasValue && a.Value != b.Value;
}
