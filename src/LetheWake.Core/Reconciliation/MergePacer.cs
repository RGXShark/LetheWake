using System.Diagnostics;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Reconciliation;

/// <summary>
/// Bound uninterrupted work on a background merge. Never wait on the foreground
/// lease itself: the writer must be able to make progress even with both cursors open.
/// </summary>
internal sealed class MergePacer(string? stateFolder)
{
    private long _last = Stopwatch.GetTimestamp();

    private bool Busy() => ExecutionLease.ActiveTransfers > 0 || stateFolder != null &&
        Directory.EnumerateFiles(stateFolder, "writer-*.busy").Any();

    // The writer never waits for us. Prefer a real idle gap over a fixed sleep:
    // waking up mid-PUT still competes with the write. Bound each pause so a
    // continuous stream of overlapping transfers cannot starve reconciliation.
    internal void YieldIfBusy(CancellationToken token)
    {
        if (Stopwatch.GetElapsedTime(_last).TotalMilliseconds < 5) return;
        var start = Stopwatch.GetTimestamp();
        while (Busy() && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 400)
        {
            if (token.WaitHandle.WaitOne(10)) token.ThrowIfCancellationRequested();
        }
        _last = Stopwatch.GetTimestamp();
    }
}
