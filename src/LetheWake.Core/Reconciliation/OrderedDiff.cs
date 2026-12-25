namespace LetheWake.Core.Reconciliation;

public enum DifferenceKind { Missing, Extra, Changed }

public readonly record struct ComparisonRow<TKey, TValue>(TKey Key, TValue Value);

public sealed record ComparisonResult(long SourceRows, long TargetRows, long Missing, long Extra, long Changed)
{
    public bool Equal => Missing == 0 && Extra == 0 && Changed == 0;
}

/// <summary>Merge two frozen streams with identical key ordering. Only two rows are retained.</summary>
public static class OrderedDiff
{
    public static ComparisonResult Compare<TKey, TValue>(
        IEnumerable<ComparisonRow<TKey, TValue>> source, IEnumerable<ComparisonRow<TKey, TValue>> target,
        IComparer<TKey> keys, Func<TValue, TValue, bool> equal, Action<DifferenceKind, TKey> difference,
        CancellationToken cancellationToken, Action<long>? progress = null)
        => Continue(source, target, keys, equal, difference, cancellationToken, progress, null, null);

    /// <summary>Merge on a dedicated worker. Only the merge yields to foreground
    /// transfers; the source and target enumerators retain their original snapshots.</summary>
    public static Task<ComparisonResult> CompareBackgroundAsync<TKey, TValue>(
        IEnumerable<ComparisonRow<TKey, TValue>> source, IEnumerable<ComparisonRow<TKey, TValue>> target,
        IComparer<TKey> keys, Func<TValue, TValue, bool> equal, Action<DifferenceKind, TKey> difference,
        CancellationToken cancellationToken, Action<long>? progress = null) =>
        ContinueBackgroundAsync(source, target, keys, equal, difference, cancellationToken,
            progress, null, null, null);

    internal static Task<ComparisonResult> ContinueBackgroundAsync<TKey, TValue>(
        IEnumerable<ComparisonRow<TKey, TValue>> source, IEnumerable<ComparisonRow<TKey, TValue>> target,
        IComparer<TKey> keys, Func<TValue, TValue, bool> equal, Action<DifferenceKind, TKey> difference,
        CancellationToken token, Action<long>? progress, ComparisonResult? previousCounts,
        Action<ComparisonResult>? save, string? stateFolder) =>
        Task.Factory.StartNew(() =>
        {
            var pacing = new MergePacer(stateFolder);
            return Continue(source, target, keys, equal, difference, token, rows =>
            {
                pacing.YieldIfBusy(token);
                progress?.Invoke(rows);
            }, previousCounts, save);
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static ComparisonResult Continue<TKey, TValue>(
        IEnumerable<ComparisonRow<TKey, TValue>> source, IEnumerable<ComparisonRow<TKey, TValue>> target,
        IComparer<TKey> keys, Func<TValue, TValue, bool> equal, Action<DifferenceKind, TKey> difference,
        CancellationToken cancellationToken, Action<long>? progress, ComparisonResult? previousCounts,
        Action<ComparisonResult>? save)
    {
        using var a = source.GetEnumerator();
        using var b = target.GetEnumerator();
        long sourceRows = 0, targetRows = 0, missing = 0, extra = 0, changed = 0, processed = 0;
        if (previousCounts is { } previous)
            (sourceRows, targetRows, missing, extra, changed) = previous;
        bool Next(IEnumerator<ComparisonRow<TKey, TValue>> cursor, ref long count)
        {
            var initial = ReferenceEquals(cursor, a) ? previousCounts?.SourceRows ?? 0 : previousCounts?.TargetRows ?? 0;
            var previous = count == initial ? default : cursor.Current.Key;
            if (!cursor.MoveNext()) return false;
            if (cursor.Current.Key is null || count > initial && keys.Compare(previous!, cursor.Current.Key) >= 0)
                throw new InvalidDataException("audit_duplicate_or_unordered_key");
            count++;
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool left = Next(a, ref sourceRows), right = Next(b, ref targetRows);
        while (left || right)
        {
            if ((processed++ & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (save != null && processed > 1 && (processed - 1) % 65536 == 0)
                    save(new(sourceRows - (left ? 1 : 0), targetRows - (right ? 1 : 0), missing, extra, changed));
                progress?.Invoke(processed - 1);
            }
            var order = !left ? 1 : !right ? -1 : keys.Compare(a.Current.Key, b.Current.Key);
            if (order < 0)
            {
                missing++;
                difference(DifferenceKind.Missing, a.Current.Key);
            }
            else if (order > 0)
            {
                extra++;
                difference(DifferenceKind.Extra, b.Current.Key);
            }
            else if (!equal(a.Current.Value, b.Current.Value))
            {
                changed++;
                difference(DifferenceKind.Changed, a.Current.Key);
            }
            if (order <= 0) left = Next(a, ref sourceRows);
            if (order >= 0) right = Next(b, ref targetRows);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(sourceRows, targetRows, missing, extra, changed);
    }
}
