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
            [1002L, "中文|原文", true, 0m],
            RowOperation.Delete));

        var raw = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
        var expected =
            "1001\u0001note,with\ncomma\u0001\\N\u000112.5\u00010\u0002" +
            "1002\u0001中文|原文\u00011\u00010\u00011\u0002";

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

    [Fact]
    public void AppendRow_PreservesEmptyNullWideNumberAndOffsetInstant()
    {
        using var encoder = new DorisRowEncoder();
        var instant = new DateTimeOffset(2026, 12, 11, 7, 0, 1, TimeSpan.FromHours(8));
        const string number = "12345678901234567890123456789012345678";
        encoder.AppendRow(new RowRecord(["", null, number, instant]));
        var raw = Encoding.UTF8.GetString(encoder.DetachRawCopy());
        Assert.Equal($"\u0001\\N\u0001{number}\u00012026-12-10 23:00:01.000000\u00010\u0002", raw);
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([instant.AddTicks(1)])));
        Assert.Throws<EncoderFallbackException>(() => encoder.AppendRow(new RowRecord(["\uD800"])));
        Assert.Equal(0, encoder.WrittenBytes);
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

    [Theory]
    [InlineData(CompressionKind.None)]
    [InlineData(CompressionKind.Zstd)]
    [InlineData(CompressionKind.Gzip)]
    public void DetachPooledRaw_And_CompressPooled_RoundTripAndDisposeSafely(CompressionKind compression)
    {
        using var encoder = new DorisRowEncoder(initialCapacity: 512);
        for (var i = 0; i < 300; i++)
        {
            encoder.AppendRow(new RowRecord([i, $"WO-{i:D6}\t备注", 12.345m]));
        }

        var expectedRaw = encoder.BuildPayload(CompressionKind.None);

        using var detached = encoder.DetachPooledRaw();
        Assert.Equal(0, encoder.WrittenBytes);
        Assert.Equal(expectedRaw, detached.Span.ToArray());

        using var compressed = DorisRowEncoder.CompressPooled(detached.Span, compression);
        if (compression == CompressionKind.None)
        {
            Assert.Equal(expectedRaw, compressed.Span.ToArray());
        }
        else
        {
            using var input = new MemoryStream(compressed.Memory.ToArray());
            using var output = new MemoryStream();
            using Stream decompressor = compression == CompressionKind.Zstd
                ? new ZstandardStream(input, CompressionMode.Decompress)
                : new GZipStream(input, CompressionMode.Decompress);
            decompressor.CopyTo(output);
            Assert.Equal(expectedRaw, output.ToArray());
        }

        // Verify encoder can lazily rent a fresh buffer for the next batch after detach
        encoder.AppendRow(new RowRecord([999, "NEXT", 1m]));
        using var nextBatch = encoder.DetachPooledRaw();
        Assert.Equal("999\u0001NEXT\u00011\u00010\u0002", Encoding.UTF8.GetString(nextBatch.Span));

        // Dispose is idempotent and accessing Memory after Dispose throws ObjectDisposedException
        nextBatch.Dispose();
        nextBatch.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = nextBatch.Memory);
    }
}
