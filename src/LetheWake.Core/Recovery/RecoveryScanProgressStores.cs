using System.Runtime.CompilerServices;
using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Resolves the durable scan-progress capability. SQLite exposes <see cref="IRecoveryScanProgressStore"/>
/// through <c>SqliteStateStore.RecoveryScan.cs</c>; any other store falls back to a process-local progress
/// store keyed by the store instance, so repeated calls on the same store still resume.
/// </summary>
internal static class RecoveryScanProgressStores
{
    private static readonly ConditionalWeakTable<IRecoveryStore, MemoryRecoveryScanProgressStore> s_fallback = new();

    public static IRecoveryScanProgressStore For(IRecoveryStore store) =>
        store as IRecoveryScanProgressStore ?? s_fallback.GetValue(store, static _ => new MemoryRecoveryScanProgressStore());
}

/// <summary>Process-local fallback for stores without the durable capability. Never survives a restart.</summary>
internal sealed class MemoryRecoveryScanProgressStore : IRecoveryScanProgressStore
{
    private readonly object _gate = new();
    private readonly Dictionary<PipelineIdentity, RecoveryScanProgress> _progress = new();

    public Task<RecoveryScanProgress?> GetRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_progress.TryGetValue(identity, out var progress) ? progress : null);
        }
    }

    public Task SaveRecoveryScanProgressAsync(PipelineIdentity identity, RecoveryScanProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _progress[identity] = progress;
        }

        return Task.CompletedTask;
    }

    public Task DeleteRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _progress.Remove(identity);
        }

        return Task.CompletedTask;
    }
}