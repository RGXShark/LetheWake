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
public sealed class DorisRowEncoder : IDisposable, LetheWake.Contracts.Plugins.V1.IBatchEncoder
{
    LetheWake.Contracts.Plugins.V1.IEncodedBatch LetheWake.Contracts.Plugins.V1.IBatchEncoder.Detach() => DetachPooledRaw();

    public const byte ColumnSeparator = 0x01;
    public const byte LineDelimiter = 0x02;

    private static readonly byte[] s_nullToken = [(byte)'\\', (byte)'N'];
    private static readonly byte[] s_trueToken = [(byte)'1'];
    private static readonly byte[] s_falseToken = [(byte)'0'];
    private static readonly UTF8Encoding s_utf8 = new(false, throwOnInvalidBytes: true);

    private byte[]? _buffer;
    private int _written;
    private int _nextCapacity;

    public DorisRowEncoder(int initialCapacity = 64 * 1024)
    {
        _nextCapacity = Math.Max(256, initialCapacity);
    }

    public int WrittenBytes => _written;

    public void Reset() => _written = 0;

    public void Dispose()
    {
        var arr = Interlocked.Exchange(ref _buffer, null);
        _written = 0;
        if (arr is not null)
        {
            ArrayPool<byte>.Shared.Return(arr);
        }
    }

    public void AppendRow(RowRecord row)
    {
        var start = _written;
        try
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

            // Last input field is consumed by the MERGE delete condition.
            WriteByte(ColumnSeparator);
            WriteByte(row.Operation == RowOperation.Delete ? (byte)'1' : (byte)'0');
            WriteByte(LineDelimiter);
        }
        catch
        {
            _written = start;
            throw;
        }
    }

    /// <summary>
    /// Transfers ownership of the pooled UTF-8 batch buffer with zero copy and zero LOH allocation.
    /// The caller must dispose the returned <see cref="PooledByteBuffer"/> once consumed.
    /// </summary>
    public PooledByteBuffer DetachPooledRaw()
    {
        var arr = _buffer;
        var len = _written;
        _written = 0;

        if (arr is null || len == 0)
        {
            return PooledByteBuffer.Empty;
        }

        _buffer = null;
        if (len > _nextCapacity)
        {
            _nextCapacity = len;
        }

        return new PooledByteBuffer(arr, len);
    }

    /// <summary>
    /// Copies out the uncompressed encoded bytes so downstream worker threads can compress in parallel.
    /// </summary>
    public byte[] DetachRawCopy()
    {
        if (_buffer is null || _written == 0)
        {
            _written = 0;
            return [];
        }

        var copy = _buffer.AsSpan(0, _written).ToArray();
        _written = 0;
        return copy;
    }

    /// <summary>
    /// Materializes the current encoded buffer with optional native compression (including .NET 11 Zstandard).
    /// </summary>
    public byte[] BuildPayload(CompressionKind compression)
    {
        if (_buffer is null || _written == 0)
        {
            return [];
        }

        return Compress(_buffer.AsSpan(0, _written), compression);
    }

    /// <summary>
    /// Stateless pooled compression entry point safe to execute concurrently across multiple writer workers.
    /// Avoids LOH allocations by streaming compressed bytes into an <see cref="ArrayPool{T}"/>-backed buffer.
    /// </summary>
    public static PooledByteBuffer CompressPooled(ReadOnlySpan<byte> raw, CompressionKind compression)
    {
        if (raw.IsEmpty)
        {
            return PooledByteBuffer.Empty;
        }

        if (compression == CompressionKind.None)
        {
            var rented = ArrayPool<byte>.Shared.Rent(raw.Length);
            raw.CopyTo(rented);
            return new PooledByteBuffer(rented, raw.Length);
        }

        var estimatedCapacity = Math.Clamp(raw.Length / 6, 4096, 8 * 1024 * 1024);
        using var output = new PooledBufferStream(estimatedCapacity);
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

        return output.DetachBuffer();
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

        using var pooled = CompressPooled(raw, compression);
        return pooled.Span.ToArray();
    }

    private void WriteValue(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                WriteBytes(s_nullToken);
                return;

            case string text:
                WriteText(text);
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
                WriteDateTimeUtf8(dto.UtcDateTime);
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
                WriteText(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                return;
        }
    }

    /// <summary>
    /// Writes yyyy-MM-dd HH:mm:ss.ffffff directly into the UTF-8 buffer with zero string allocation.
    /// </summary>
    private void WriteDateTimeUtf8(DateTime dt)
    {
        if (dt.Ticks % 10 != 0)
        {
            throw new InvalidDataException("timestamp_precision_exceeded");
        }

        var span = GetSpan(26);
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
        Advance(26);
    }

    /// <summary>
    /// Writes yyyy-MM-dd directly into the UTF-8 buffer with zero string allocation.
    /// </summary>
    private void WriteDateOnlyUtf8(DateOnly date)
    {
        var span = GetSpan(10);
        WriteFourDigits(span, 0, date.Year);
        span[4] = (byte)'-';
        WriteTwoDigits(span, 5, date.Month);
        span[7] = (byte)'-';
        WriteTwoDigits(span, 8, date.Day);
        Advance(10);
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

    private void WriteText(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        // Without a negotiated CSV escaping protocol these inputs either change field
        // boundaries or become SQL NULL. Refuse the whole row rather than alter it.
        if (text == @"\N" || text.AsSpan().IndexOfAny((char)ColumnSeparator, (char)LineDelimiter) >= 0)
        {
            throw new InvalidDataException("unrepresentable_stream_load_field");
        }

        var span = GetSpan(s_utf8.GetMaxByteCount(text.Length));
        Advance(s_utf8.GetBytes(text.AsSpan(), span));
    }

    private void WriteUtf8String(string asciiText)
    {
        var span = GetSpan(asciiText.Length);
        var written = Encoding.UTF8.GetBytes(asciiText.AsSpan(), span);
        Advance(written);
    }

    private void WriteFormatted(int value)
    {
        var span = GetSpan(16);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Int32 into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(long value)
    {
        var span = GetSpan(24);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Int64 into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(short value)
    {
        var span = GetSpan(8);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Int16 into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(byte value)
    {
        var span = GetSpan(4);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Byte into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(decimal value)
    {
        var span = GetSpan(40);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Decimal into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(double value)
    {
        var span = GetSpan(32);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Double into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(float value)
    {
        var span = GetSpan(24);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Single into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteFormatted(Guid value)
    {
        var span = GetSpan(40);
        if (!Utf8Formatter.TryFormat(value, span, out var written))
        {
            throw new InvalidOperationException("Failed to format Guid into UTF-8 buffer.");
        }

        Advance(written);
    }

    private void WriteByte(byte b)
    {
        var span = GetSpan(1);
        span[0] = b;
        Advance(1);
    }

    private void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        var span = GetSpan(bytes.Length);
        bytes.CopyTo(span);
        Advance(bytes.Length);
    }

    private Span<byte> GetSpan(int sizeHint)
    {
        var required = checked(_written + Math.Max(1, sizeHint));
        var buf = _buffer;
        if (buf is null)
        {
            buf = ArrayPool<byte>.Shared.Rent(Math.Max(_nextCapacity, required));
            _buffer = buf;
        }
        else if (required > buf.Length)
        {
            var nextSize = (int)Math.Min(Array.MaxLength, Math.Max((long)buf.Length * 2, required));
            if (nextSize < required)
            {
                throw new InvalidOperationException($"Encoded batch size {required} exceeds maximum array length.");
            }

            var resized = ArrayPool<byte>.Shared.Rent(nextSize);
            buf.AsSpan(0, _written).CopyTo(resized);
            ArrayPool<byte>.Shared.Return(buf);
            _buffer = resized;
            buf = resized;
        }

        return buf.AsSpan(_written);
    }

    private void Advance(int count) => _written += count;
}
