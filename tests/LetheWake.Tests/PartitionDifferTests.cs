using LetheWake.Contracts;
using LetheWake.Core;
using Xunit;

namespace LetheWake.Tests;

public sealed class PartitionDifferTests
{
    [Fact]
    public void Diff_DetectsRowCountChecksumMissingAndExtraMismatches()
    {
        var day1 = new DateOnly(2026, 12, 1);
        var day2 = new DateOnly(2026, 12, 2);
        var day3 = new DateOnly(2026, 12, 3);
        var day4 = new DateOnly(2026, 12, 4);
        var day5 = new DateOnly(2026, 12, 5);

        PartitionFingerprint[] source =
        [
            new(day1, 100, 500.00m),
            new(day2, 101, 500.00m),
            new(day3, 100, 505.00m),
            new(day4, 50, 10.00m)
        ];

        PartitionFingerprint[] target =
        [
            new(day1, 100, 500.00m),
            new(day2, 100, 500.00m),
            new(day3, 100, 500.00m),
            new(day5, 20, 5.00m)
        ];

        var diffs = PartitionDiffer.Diff(source, target);

        Assert.Equal(4, diffs.Count);
        Assert.Equal((day2, "RowCountMismatch"), (diffs[0].PartitionDay, diffs[0].Reason));
        Assert.Equal((day3, "ChecksumMismatch"), (diffs[1].PartitionDay, diffs[1].Reason));
        Assert.Equal((day4, "MissingInTarget"), (diffs[2].PartitionDay, diffs[2].Reason));
        Assert.Equal((day5, "ExtraInTarget"), (diffs[3].PartitionDay, diffs[3].Reason));
    }
}
