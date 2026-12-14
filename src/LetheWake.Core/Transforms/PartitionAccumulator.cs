using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Transforms;

/// <summary>
/// Independent source scan. Only the current row and exact running sums are retained.
/// Match FingerprintSqlWriter's UTF-8 MD5 protocol, including its null and fixed-scale rules.
/// </summary>
internal sealed class PartitionAccumulator
{
    private readonly DateOnly _day;
    private readonly IReadOnlyList<ColumnSchema> _columns;
    private readonly int[] _hashColumns;
    private readonly int _numeric;
    private readonly int _scale;
    private readonly int _partition;
    private readonly StringBuilder _row = new();
    private BigInteger? _sum;
    private long? _hash;
    private long _count;

    public PartitionAccumulator(TableSyncConfig output, DateOnly day)
    {
        _day = day;
        _columns = output.ResolvedSchema!.Columns;
        var ordinals = _columns.Select((column, i) => (column.Name, Index: i))
            .ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        _partition = output.PartitionColumn is { } name && ordinals.TryGetValue(name, out var p) ? p
            : throw new InvalidOperationException("partition_required");
        _numeric = string.IsNullOrWhiteSpace(output.ChecksumNumericColumn) ? -1 : ordinals[output.ChecksumNumericColumn];
        _scale = _numeric < 0 ? 0 : FingerprintSqlWriter.SumScale(output);
        _hashColumns = output.ChecksumColumns.Select(name => ordinals[name]).ToArray();
        if (output.Transforms.Count > 0 && _numeric < 0 && _hashColumns.Length == 0)
            throw new InvalidOperationException("transform_checksum_required");
        if (_hashColumns.Any(i => _columns[i].CanonicalType is CanonicalType.Binary or CanonicalType.Double))
            throw new InvalidOperationException("unsupported_checksum_type");
    }

    public void CheckInput(RowRecord row)
    {
        // Check even the rows that the filter will discard. An incomplete or misrouted
        // read must never become permission to replace the requested day with an empty set.
        if (row.Operation != RowOperation.Upsert || row.Values.Length != _columns.Count ||
            row.Values[_partition] is not { } value || TransformValue.Day(value) != _day)
            throw new InvalidOperationException("partition_range_invalid");
    }

    public void Add(RowRecord row)
    {
        _count = checked(_count + 1);
        if (_numeric >= 0 && row.Values[_numeric] is { } numeric and not DBNull)
        {
            var text = TransformValue.Text(numeric, _columns[_numeric]);
            var units = BigInteger.Parse(text.Replace(".", ""), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            _sum = (_sum ?? BigInteger.Zero) + units;
        }
        if (_hashColumns.Length == 0) return;
        _row.Clear();
        foreach (var i in _hashColumns)
        {
            if (_row.Length > 0) _row.Append('|');
            if (row.Values[i] is not { } value || value is DBNull)
            {
                _row.Append('N');
                continue;
            }
            var text = TransformValue.Text(value, _columns[i]);
            var digest = MD5.HashData(Encoding.UTF8.GetBytes(text));
            _row.Append('V').Append(Convert.ToHexStringLower(digest));
        }
        var rowHash = MD5.HashData(Encoding.UTF8.GetBytes(_row.ToString()));
        _hash = checked((_hash ?? 0) + BinaryPrimitives.ReadUInt32BigEndian(rowHash));
    }

    public PartitionFingerprint Finish()
    {
        decimal? sum = null;
        if (_sum is { } units)
        {
            var digits = BigInteger.Abs(units).ToString(CultureInfo.InvariantCulture).PadLeft(_scale + 1, '0');
            if (digits.Length > 38) throw new InvalidOperationException("checksum_precision_exceeded");
            if (_scale > 0) digits = digits.Insert(digits.Length - _scale, ".");
            sum = ExactDecimal.Parse(units.Sign < 0 ? "-" + digits : digits);
        }
        return new PartitionFingerprint(_day, _count, sum, _hash);
    }
}
