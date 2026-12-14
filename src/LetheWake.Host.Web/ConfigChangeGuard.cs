using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Host.Web;

/// <summary>
/// Guard both ends of a remap with the same physical locks as the engine. We never
/// wait for a running task under the configuration lock. The operator may retry later.
/// </summary>
internal sealed class ConfigChangeGuard : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _locks = [];

    public static async Task<ConfigChangeGuard> AcquireAsync(IStateStore? store,
        LetheWakeConfig current, LetheWakeConfig next, CancellationToken ct)
    {
        var guard = new ConfigChangeGuard();
        if (store is null) return guard; // The standalone in-memory config editor has no execution service.

        var proposed = next.Tables.Select(t => TablePlan.Create(next, t))
            .ToDictionary(p => p.PipelineId, StringComparer.OrdinalIgnoreCase);
        var targets = new SortedSet<string>(StringComparer.Ordinal);
        var changed = new HashSet<PipelineIdentity>();
        foreach (var table in current.Tables)
        {
            var id = string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId;
            proposed.Remove(id, out var replacement);
            if (next.Tables.Any(t => ReferenceEquals(t, table)) && ReferenceEquals(next.WideTables, current.WideTables)) continue;
            var old = TablePlan.Create(current, table);
            if (replacement?.MappingHash == old.MappingHash &&
                Dependencies(current, table) == Dependencies(next, next.Tables.Single(t => t.Name == replacement.Identity.TableName))) continue;
            targets.Add(old.TargetKey);
            changed.Add(old.Identity);
            if (replacement is not null)
            {
                targets.Add(replacement.TargetKey);
                changed.Add(replacement.Identity);
            }
        }
        // A newly created alias can also claim a target with outstanding work. The
        // original mapping may be restored to recover its own batches.
        if (next.DocumentV2 is not null)
            foreach (var added in proposed.Values) targets.Add(added.TargetKey);
        if (targets.Count == 0) return guard;
        if (store is not IRecoveryStore recovery) throw new InvalidOperationException("durable_state_required");
        try
        {
            await store.InitializeAsync(ct);
            foreach (var key in targets)
            {
                guard._locks.Add(await store.TryAcquireTableLockAsync("target", key, ct)
                    ?? throw new InvalidOperationException("target_busy"));
            }
            foreach (var identity in changed)
            {
                if (await recovery.HasIncompatibleWorkAsync(identity, ct) ||
                    (await recovery.GetOpenBatchesAsync(identity, ct)).Count != 0 ||
                    (await recovery.GetPendingAsync(identity, ct)).Count != 0)
                {
                    throw new InvalidOperationException("mapping_has_unfinished_work");
                }
            }
            foreach (var added in proposed.Values)
                if (await recovery.HasIncompatibleWorkAsync(added.Identity, ct))
                    throw new InvalidOperationException("mapping_has_unfinished_work");
            return guard;
        }
        catch
        {
            await guard.DisposeAsync();
            throw;
        }
    }

    private static string Dependencies(LetheWakeConfig config, TableSyncConfig table) =>
        JsonSerializer.Serialize(new
        {
            table.DownstreamMaterializedViews, table.DedicatedOracleMlog, table.PurgeOracleMlogAfterSync,
            table.Parallelism, table.WriteParallelism, table.BatchRowCount, table.MaxBatchBytes,
            Views = config.WideTables.Where(w => w.UpstreamTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase))
        });

    public async ValueTask DisposeAsync()
    {
        for (int i = _locks.Count - 1; i >= 0; i--) await _locks[i].DisposeAsync();
    }
}
