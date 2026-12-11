using LetheWake.Contracts;

namespace LetheWake.Core;

public static class PartitionDiffer
{
    public static IReadOnlyList<PartitionDiff> Diff(
        IReadOnlyList<PartitionFingerprint> sourceFingerprints,
        IReadOnlyList<PartitionFingerprint> targetFingerprints,
        decimal checksumTolerance = 0.0001m)
    {
        var sourceMap = sourceFingerprints.ToDictionary(x => x.PartitionDay);
        var targetMap = targetFingerprints.ToDictionary(x => x.PartitionDay);
        var allDays = sourceMap.Keys.Union(targetMap.Keys).OrderBy(d => d);

        var diffs = new List<PartitionDiff>();
        foreach (var day in allDays)
        {
            var hasSource = sourceMap.TryGetValue(day, out var src);
            var hasTarget = targetMap.TryGetValue(day, out var dst);

            if (hasSource && !hasTarget)
            {
                if (src!.RowCount > 0)
                {
                    diffs.Add(new PartitionDiff(
                        day,
                        src.RowCount,
                        0,
                        src.NumericChecksum,
                        null,
                        "MissingInTarget",
                        src.HashChecksum,
                        null));
                }
                continue;
            }

            if (!hasSource && hasTarget)
            {
                if (dst!.RowCount > 0)
                {
                    diffs.Add(new PartitionDiff(
                        day,
                        0,
                        dst.RowCount,
                        null,
                        dst.NumericChecksum,
                        "ExtraInTarget",
                        null,
                        dst.HashChecksum));
                }
                continue;
            }

            if (src!.RowCount != dst!.RowCount)
            {
                diffs.Add(new PartitionDiff(
                    day,
                    src.RowCount,
                    dst.RowCount,
                    src.NumericChecksum,
                    dst.NumericChecksum,
                    "RowCountMismatch",
                    src.HashChecksum,
                    dst.HashChecksum));
                continue;
            }

            if (src.NumericChecksum.HasValue || dst.NumericChecksum.HasValue)
            {
                var srcVal = src.NumericChecksum ?? 0m;
                var dstVal = dst.NumericChecksum ?? 0m;
                if (Math.Abs(srcVal - dstVal) > checksumTolerance)
                {
                    diffs.Add(new PartitionDiff(
                        day,
                        src.RowCount,
                        dst.RowCount,
                        src.NumericChecksum,
                        dst.NumericChecksum,
                        "ChecksumMismatch",
                        src.HashChecksum,
                        dst.HashChecksum));
                    continue;
                }
            }

            if (src.HashChecksum.HasValue || dst.HashChecksum.HasValue)
            {
                if (src.HashChecksum != dst.HashChecksum)
                {
                    diffs.Add(new PartitionDiff(
                        day,
                        src.RowCount,
                        dst.RowCount,
                        src.NumericChecksum,
                        dst.NumericChecksum,
                        "HashChecksumMismatch",
                        src.HashChecksum,
                        dst.HashChecksum));
                }
            }
        }

        return diffs;
    }
}
