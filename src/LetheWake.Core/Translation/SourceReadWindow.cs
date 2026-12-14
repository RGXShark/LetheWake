using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

public static class SourceReadWindow
{
    public static DateTime Since(TableSyncConfig table, SyncWatermark? watermark)
    {
        // Database DATETIME/DATE values are wall-clock values. Do not re-interpret them
        // in a potentially different local time zone after restoring a checkpoint.
        var time = watermark?.LastUpdateTime?.DateTime
            ?? throw new InvalidOperationException("initialization_required");
        var ticks = (long)Math.Max(0, table.LookbackSeconds) * TimeSpan.TicksPerSecond;
        var floor = watermark.InitialFloor?.DateTime.Ticks ?? 0;
        return new DateTime(Math.Max(floor, time.Ticks - ticks), DateTimeKind.Unspecified);
    }

    public static IReadOnlyList<SplitSpec> NumericSplits(string column, long minId, long maxId, int desiredSplits)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(desiredSplits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxId, minId);
        // Both span and the final, exclusive cursor can exceed Int64.MaxValue.
        var span = (Int128)maxId - minId + 1;
        var step = (span + desiredSplits - 1) / desiredSplits;
        var splits = new List<SplitSpec>();
        for (Int128 cursor = minId; cursor <= maxId; cursor += step)
        {
            var end = Int128.Min(maxId, cursor + step - 1);
            splits.Add(new NumericRangeSplit($"pk_{splits.Count:D3}", column, (long)cursor, (long)end));
        }

        return splits;
    }
}
