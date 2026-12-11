using System.IO.Compression;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core;
using Xunit;

namespace LetheWake.Tests;

public sealed class DorisRowEncoderTests
{
    [Fact]
    public void AppendRow_EncodesControlDelimitersNullsAndDeleteSign()
    {
        var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord(
            [1001L, "note,with\ncomma", null, 12.5m],
            RowOperation.Upsert));
        encoder.AppendRow(new RowRecord(
            [1002L, "bad\x01text\x02here", true, 0m],
            RowOperation.Delete));

        var raw = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
        var expected =
            "1001\u0001note,with\ncomma\u0001\\N\u000112.5\u00010\u0002" +
            "1002\u0001bad text here\u00011\u00010\u00011\u0002";

        Assert.Equal(expected, raw);
    }

    [Fact]
    public void AppendRow_FormatsDateTimeMicrosecondsAndDateOnlyExact()
    {
        var encoder = new DorisRowEncoder();
        var dt = new DateTime(2026, 12, 11, 8, 5, 9).AddMicroseconds(123456);
        var dateOnly = new DateOnly(2026, 1, 9);
        encoder.AppendRow(new RowRecord([dt, dateOnly]));

        var raw = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
        Assert.Equal("2026-12-11 08:05:09.123456\u00012026-01-09\u00010\u0002", raw);
    }

    [Theory]
    [InlineData(CompressionKind.Zstd)]
    [InlineData(CompressionKind.Gzip)]
    public void BuildPayload_CompressedRoundTrip_MatchesRawUtf8(CompressionKind compression)
    {
        var encoder = new DorisRowEncoder();
        for (var i = 0; i < 200; i++)
        {
            encoder.AppendRow(new RowRecord([i, $"LOT-{i:D6}", 99.25m, new DateTime(2026, 12, 10, 10, 0, 0)]));
        }

        var raw = encoder.BuildPayload(CompressionKind.None);
        var compressed = encoder.BuildPayload(compression);

        Assert.True(compressed.Length < raw.Length);

        using var input = new MemoryStream(compressed);
        using var output = new MemoryStream();
        using Stream decompressor = compression switch
        {
            CompressionKind.Zstd => new ZstandardStream(input, CompressionMode.Decompress),
            CompressionKind.Gzip => new GZipStream(input, CompressionMode.Decompress),
            _ => throw new ArgumentOutOfRangeException(nameof(compression))
        };
        decompressor.CopyTo(output);

        Assert.Equal(raw, output.ToArray());
    }
}
