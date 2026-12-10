using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core;

/// <summary>
/// Encodes tabular rows into Doris Stream Load delimited UTF-8 payloads using control-character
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
    /// Materializes the current encoded buffer with optional native compression (including .NET 11 Zstandard).
    /// </summary>
    public byte[] BuildPayload(CompressionKind compression)
    {
        var raw = _buffer.WrittenSpan;
        if (compression == CompressionKind.None || raw.IsEmpty)
        {
            return raw.ToArray();
        }

        using var output = new MemoryStream(raw.Length / 2);
        switch (compression)
        {
            case CompressionKind.Zstd:
                using (var zstd = new ZstandardStream(output, CompressionMode.Compress, leaveOpen: true))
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
                WriteUtf8String(dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                return;

            case DateTimeOffset dto:
                WriteUtf8String(dto.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                return;

            case DateOnly date:
                WriteUtf8String(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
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
