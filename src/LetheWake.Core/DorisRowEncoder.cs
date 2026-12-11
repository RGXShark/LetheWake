using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core;

/// <summary>
/// Low-allocation encoder for Apache Doris Stream Load delimited UTF-8 payloads using control-character
/// separators (0x01 column separator, 0x02 line delimiter) to avoid CSV quoting conflicts with
/// commas and newlines commonly present in MES/OA text fields.
/// </summary>
public sealed class DorisRowEncoder
{
    public const byte ColumnSeparator = 0x01;
    public const byte LineDelimiter = 0x02;

    private static readonly byte[] s_nullToken = [(byte)'\\', (byte)'N'];
    private static readonly byte[] s_trueToken = [(byte)'1'];
    private static readonly byte[] s_falseToken = [(byte)'0'];

    private readonly ArrayBufferWriter<byte> _buffer;

    public DorisRowEncoder(int initialCapacity = 64 * 1024)
    {
        _buffer = new ArrayBufferWriter<byte>(initialCapacity);
    }

    public int WrittenBytes => _buffer.WrittenCount;

    public void Reset() => _buffer.Clear();

    public void AppendRow(RowRecord row)
    {
        var values = row.Values;
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                WriteByte(ColumnSeparator);
            }

            WriteValue(values[i]);
        }

        // Trailing __DORIS_DELETE_SIGN__ column (0 = upsert, 1 = delete)
        WriteByte(ColumnSeparator);
        WriteByte(row.Operation == RowOperation.Delete ? (byte)'1' : (byte)'0');
        WriteByte(LineDelimiter);
    }

    /// <summary>
    /// Copies out the uncompressed encoded bytes so downstream worker threads can compress in parallel.
    /// </summary>
    public byte[] DetachRawCopy()
    {
        var copy = _buffer.WrittenSpan.ToArray();
        _buffer.Clear();
        return copy;
    }

    /// <summary>
    /// Materializes the current encoded buffer with optional native compression (including .NET 11 Zstandard).
    /// </summary>
    public byte[] BuildPayload(CompressionKind compression)
    {
        return Compress(_buffer.WrittenSpan, compression);
    }

    /// <summary>
    /// Stateless compression entry point safe to execute concurrently across multiple writer workers.
    /// Uses CompressionLevel.Fastest to maximize high-throughput streaming speed while retaining strong compression.
    /// </summary>
    public static byte[] Compress(ReadOnlySpan<byte> raw, CompressionKind compression)
    {
        if (compression == CompressionKind.None || raw.IsEmpty)
        {
            return raw.ToArray();
        }

        using var output = new MemoryStream(Math.Max(256, raw.Length / 4));
        switch (compression)
        {
            case CompressionKind.Zstd:
                using (var zstd = new ZstandardStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zstd.Write(raw);
                }
                break;

            case CompressionKind.Gzip:
                using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gzip.Write(raw);
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported compression kind.");
        }

        return output.ToArray();
    }

    private void WriteValue(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                WriteBytes(s_nullToken);
                return;

            case string text:
                WriteSanitizedUtf8(text);
                return;

            case bool flag:
                WriteBytes(flag ? s_trueToken : s_falseToken);
                return;

            case int i32:
                WriteFormatted(i32);
                return;

            case long i64:
                WriteFormatted(i64);
                return;

            case short i16:
                WriteFormatted(i16);
                return;

            case byte u8:
                WriteFormatted(u8);
                return;

            case decimal dec:
                WriteFormatted(dec);
                return;

            case double f64:
                WriteFormatted(f64);
                return;

            case float f32:
                WriteFormatted(f32);
                return;

            case DateTime dt:
                WriteDateTimeUtf8(dt);
                return;

            case DateTimeOffset dto:
                WriteDateTimeUtf8(dto.DateTime);
                return;

            case DateOnly date:
                WriteDateOnlyUtf8(date);
                return;

            case Guid guid:
                WriteFormatted(guid);
                return;

            case byte[] bytes:
                WriteUtf8String(Convert.ToBase64String(bytes));
                return;

            default:
                WriteSanitizedUtf8(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                return;
        }
    }

    /// <summary>
    /// Writes yyyy-MM-dd HH:mm:ss.ffffff directly into the UTF-8 buffer with zero string allocation.
    /// </summary>
    private void WriteDateTimeUtf8(DateTime dt)
    {
        var span = _buffer.GetSpan(26);
        WriteFourDigits(span, 0, dt.Year);
        span[4] = (byte)'-';
        WriteTwoDigits(span, 5, dt.Month);
        span[7] = (byte)'-';
        WriteTwoDigits(span, 8, dt.Day);
        span[10] = (byte)' ';
        WriteTwoDigits(span, 11, dt.Hour);
        span[13] = (byte)':';
        WriteTwoDigits(span, 14, dt.Minute);
        span[16] = (byte)':';
        WriteTwoDigits(span, 17, dt.Second);
        span[19] = (byte)'.';

        var microseconds = (int)((dt.Ticks % TimeSpan.TicksPerSecond) / 10);
        WriteSixDigits(span, 20, microseconds);
        _buffer.Advance(26);
    }

    /// <summary>
    /// Writes yyyy-MM-dd directly into the UTF-8 buffer with zero string allocation.
    /// </summary>
    private void WriteDateOnlyUtf8(DateOnly date)
    {
        var span = _buffer.GetSpan(10);
        WriteFourDigits(span, 0, date.Year);
        span[4] = (byte)'-';
        WriteTwoDigits(span, 5, date.Month);
        span[7] = (byte)'-';
        WriteTwoDigits(span, 8, date.Day);
        _buffer.Advance(10);
    }

    private static void WriteTwoDigits(Span<byte> span, int offset, int value)
    {
        span[offset] = (byte)('0' + (value / 10));
        span[offset + 1] = (byte)('0' + (value % 10));
    }

    private static void WriteFourDigits(Span<byte> span, int offset, int value)
    {
        span[offset] = (byte)('0' + ((value / 1000) % 10));
        span[offset + 1] = (byte)('0' + ((value / 100) % 10));
        span[offset + 2] = (byte)('0' + ((value / 10) % 10));
        span[offset + 3] = (byte)('0' + (value % 10));
    }

    private static void WriteSixDigits(Span<byte> span, int offset, int value)
    {
        span[offset] = (byte)('0' + ((value / 100_000) % 10));
        span[offset + 1] = (byte)('0' + ((value / 10_000) % 10));
        span[offset + 2] = (byte)('0' + ((value / 1_000) % 10));
        span[offset + 3] = (byte)('0' + ((value / 100) % 10));
        span[offset + 4] = (byte)('0' + ((value / 10) % 10));
        span[offset + 5] = (byte)('0' + (value % 10));
    }

    private void WriteSanitizedUtf8(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        var span = _buffer.GetSpan(maxBytes);
        var written = Encoding.UTF8.GetBytes(text.AsSpan(), span);

        // Guard against embedded control characters breaking Doris Stream Load framing
        for (var i = 0; i < written; i++)
        {
            if (span[i] == ColumnSeparator || span[i] == LineDelimiter)
            {
                span[i] = (byte)' ';
            }
        }

        _buffer.Advance(written);
    }

    private void WriteUtf8String(string asciiText)
    {
        var span = _buffer.GetSpan(asciiText.Length);
        var written = Encoding.UTF8.GetBytes(asciiText.AsSpan(), span);
        _buffer.Advance(written);
    }

    private void WriteFormatted(int value)
    {
        var span = _buffer.GetSpan(16);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Int32 into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(long value)
    {
        var span = _buffer.GetSpan(24);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Int64 into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(short value)
    {
        var span = _buffer.GetSpan(8);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Int16 into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(byte value)
    {
        var span = _buffer.GetSpan(4);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Byte into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(decimal value)
    {
        var span = _buffer.GetSpan(40);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Decimal into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(double value)
    {
        var span = _buffer.GetSpan(32);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Double into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(float value)
    {
        var span = _buffer.GetSpan(24);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Single into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteFormatted(Guid value)
    {
        var span = _buffer.GetSpan(40);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Guid into UTF-8 buffer.");
        }

        _buffer.Advance(written);
    }

    private void WriteByte(byte b)
    {
        var span = _buffer.GetSpan(1);
        span[0] = b;
        _buffer.Advance(1);
    }

    private void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        var span = _buffer.GetSpan(bytes.Length);
        bytes.CopyTo(span);
        _buffer.Advance(bytes.Length);
    }
}
