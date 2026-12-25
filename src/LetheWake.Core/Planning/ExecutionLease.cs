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
    private int _disposed;
    private static int s_transfers;
    private bool _active;
    private long _started;
    internal static int ActiveTransfers => Volatile.Read(ref s_transfers);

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
            // Advisory signal for other hosts sharing this state path. A unique handle
            // prevents one finishing job from clearing a concurrent writer's signal.
            var folder = Path.GetFullPath(config.StateDbPath) + ".audit";
            if (Directory.Exists(folder))
            {
                try
                {
                    lease._held.Add(new FileStream(Path.Combine(folder, $"writer-{Guid.NewGuid():N}.busy"),
                        FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete,
                        1, FileOptions.DeleteOnClose));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // An advisory signal must never prevent an incremental write.
                }
            }
            lease._active = true;
            lease._started = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Increment(ref s_transfers);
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

    /// <summary>
    /// Releases every held lock in strict reverse acquisition order and then returns the reserved buffer
    /// budget. One failing handle never strands the remaining locks. Disposal is idempotent: the lease is
    /// only released once, and only after every caller that awaited the pipeline has observed its exit.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_active)
        {
            Interlocked.Decrement(ref s_transfers);
            LetheWake.Core.Reconciliation.AuditThrottle.Observe(
                System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
        }
        Exception? firstError = null;
        for (var i = _held.Count - 1; i >= 0; i--)
        {
            try
            {
                await _held[i].DisposeAsync();
            }
            catch (Exception ex)
            {
                firstError ??= ex;
            }
        }
        _held.Clear();
        if (_reservedBytes != 0) PipelineMetrics.Reserve(-Interlocked.Exchange(ref _reservedBytes, 0));
        if (firstError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
    }
}
