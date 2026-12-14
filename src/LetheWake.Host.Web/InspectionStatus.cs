using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Host.Web;

/// <summary>Overlay a later, proved single-day repair on the most recent relevant report only.
/// Leave the original mismatch values and the stored inspection history untouched.</summary>
internal static class InspectionStatus
{
    public static async Task<IReadOnlyList<InspectionReport>> ProjectAsync(
        LetheWakeConfig config, IStateStore store, IReadOnlyList<InspectionReport> reports, CancellationToken ct)
    {
        if (store is not IVerifiedRepairStore evidence) return reports;
        // A skipped or unrelated historical report must not widen the evidence query.
        var since = reports.Where(r => r.Succeeded && !r.Skipped && r.Mismatches.Count > 0)
            .Min(r => (DateTimeOffset?)r.CheckedAtUtc);
        if (since is null) return reports;

        var proofs = await evidence.GetVerifiedRepairsAsync(config.ProjectName, since.Value, ct);
        if (proofs.Count == 0) return reports;
        var byPipe = proofs.ToLookup(p => p.PipelineId, StringComparer.Ordinal);
        var output = reports.ToArray();
        foreach (var group in reports.Select((report, index) => (report, index))
            .GroupBy(x => x.report.TableName, StringComparer.OrdinalIgnoreCase))
        {
            var table = config.Tables.Find(t => string.Equals(t.Name, group.Key, StringComparison.OrdinalIgnoreCase));
            if (table is null) continue;
            TablePlan plan;
            try
            {
                plan = TablePlan.Create(config, table);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
            {
                // An unresolved mapping cannot prove that the displayed target was repaired.
                continue;
            }
            var days = byPipe[plan.PipelineId].Where(p => p.MappingHash == plan.MappingHash && p.TargetKey == plan.TargetKey)
                .GroupBy(p => p.Day).ToDictionary(g => g.Key, g => g.Max(x => x.VerifiedAtUtc));
            if (days.Count == 0) continue;
            foreach (var (report, index) in group.OrderByDescending(x => x.report.CheckedAtUtc))
            {
                if (report.Skipped || !report.Succeeded) continue;
                var verified = report.Mismatches.Select(d => d.PartitionDay)
                    .Where(d => report.FromDay <= d && d <= report.ToDay &&
                        days.TryGetValue(d, out var time) && time > report.CheckedAtUtc).ToArray();
                if (verified.Length != 0)
                {
                    output[index] = report with
                    {
                        HealedPartitions = report.HealedPartitions.Union(verified).ToArray(),
                        VerifiedPartitions = (report.VerifiedPartitions ?? []).Union(verified).ToArray()
                    };
                }
                // Assign the proof to the last inspection that preceded it. A later inspection
                // cannot consume the proof or erase a completed repair from the recent totals.
                foreach (var day in days.Keys.Where(d => report.FromDay <= d && d <= report.ToDay &&
                    days[d] > report.CheckedAtUtc).ToArray())
                    days.Remove(day);
                if (days.Count == 0) break;
            }
        }
        return output;
    }
}
