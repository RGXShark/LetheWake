using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Core.Planning;

/// <summary>
/// Slots are OS leases in the state directory, shared by the CLI and Web processes.
/// Fail fast instead of waiting while holding a partial set of resources.
/// </summary>
internal sealed class ExecutionLease : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _held = [];
    private long _reservedBytes;

    public static async Task<ExecutionLease> AcquireAsync(IStateStore store, LetheWakeConfig config,
        TableSyncConfig table, TablePlan plan, bool full, CancellationToken ct)
    {
        var lease = new ExecutionLease();
        try
        {
            await lease.LockAsync(store, config.ProjectName, table.Name, ct);
            await lease.LockAsync(store, "pipeline", TablePlan.Hash(new { config.ProjectName, plan.PipelineId }), ct);
            await lease.LockAsync(store, "target", plan.TargetKey, ct);
            var limits = config.Limits;
            var readers = full ? table.Parallelism : 1;
            var writers = table.IncrementalStrategy == IncrementalStrategy.OracleMlog && !full ? 1 : table.WriteParallelism;
            await lease.ReserveAsync(store, "tables", 1, limits.MaxConcurrentTables, ct);
            await lease.ReserveAsync(store, "read:" + plan.SourceKey, readers, limits.MaxReadersPerSource, ct);
            await lease.ReserveAsync(store, "write", writers, limits.MaxWriters, ct);

            // Reserve for readers, bounded queue, writers and compression. This is
            // admission control for batch memory, not a cap on the process heap.
            var bytes = checked((long)table.MaxBatchBytes * (2L * readers + 2L * Math.Max(2, writers) + 3L * writers));
            var slot = Math.Min(16, limits.BufferBudgetMiB);
            var units = checked((int)Math.Ceiling(bytes / (slot * 1048576.0)));
            await lease.ReserveAsync(store, "buffers", units, limits.BufferBudgetMiB / slot, ct);
            lease._reservedBytes = (long)units * slot * 1048576;
            PipelineMetrics.Reserve(lease._reservedBytes);
            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    private async Task LockAsync(IStateStore store, string scope, string key, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var handle = await store.TryAcquireTableLockAsync(scope, key, ct);
            if (handle is not null)
            {
                _held.Add(handle);
                return;
            }
            // A just-released file may still be in use briefly on Windows.
            if (attempt == 2) throw new InvalidOperationException("target_busy");
            await Task.Delay(5 << attempt, ct);
        }
    }

    private async Task ReserveAsync(IStateStore store, string group, int requested, int capacity, CancellationToken ct)
    {
        if (requested > capacity) throw new InvalidOperationException($"budget_exceeded: {group}");
        for (var slot = 0; slot < capacity; slot++)
        {
            var handle = await store.TryAcquireTableLockAsync("resource:" + group, slot.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            if (handle is null) continue;
            _held.Add(handle);
            if (--requested == 0) return;
        }

        throw new InvalidOperationException($"budget_busy: {group}");
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _held.Count - 1; i >= 0; i--) await _held[i].DisposeAsync();
        _held.Clear();
        if (_reservedBytes != 0) PipelineMetrics.Reserve(-Interlocked.Exchange(ref _reservedBytes, 0));
    }
}
