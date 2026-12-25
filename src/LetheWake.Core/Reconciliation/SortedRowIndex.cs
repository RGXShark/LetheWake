using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Reconciliation;

/// <summary>Quota shared by both sides of one comparison. Spill keys never leave the process.</summary>
public sealed class ComparisonBudget
{
    private long _remaining;
    public long MemoryBytes { get; }
    public long SpillBytes { get; private set; }

    public ComparisonBudget(VerificationPolicy policy)
    {
        if (policy.MemoryMiB is < 4 or > 1048576 || policy.TempMiB is < 0 or > 1073741824 ||
            policy.MaxDelayPercent is < 0 or > 100 || policy.MaxRowsPerSecond < 1 ||
            policy.IntervalHours is < 1 or > 8760 || !Enum.IsDefined(policy.Ownership) ||
            !Enum.IsDefined(policy.Mode) || policy.WindowStartHourUtc is < 0 or > 23 ||
            policy.WindowEndHourUtc is < 0 or > 23 ||
            policy.WindowStartHourUtc.HasValue != policy.WindowEndHourUtc.HasValue)
            throw new InvalidOperationException("verification_policy_invalid");
        MemoryBytes = policy.MemoryMiB * 1048576L;
        _remaining = policy.TempMiB * 1048576L;
    }

    internal void Reserve(long bytes)
    {
        if (bytes > _remaining) throw new InvalidOperationException("audit_temp_limit");
        _remaining -= bytes;
        SpillBytes += bytes;
    }
}

public sealed class SortedRowIndex : IDisposable
{
    private readonly ComparisonBudget _budget;
    private readonly string _folder;
    private readonly List<ComparisonRow<string, byte[]>> _buffer = [];
    private readonly List<string> _runs = [];
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly AesGcm _cipher;
    private readonly CancellationToken _ct;
    private long _memory;
    private bool _sealed;
    private int _file;
    public long Count { get; private set; }

    public SortedRowIndex(ComparisonBudget budget, string directory, CancellationToken ct)
    {
        _budget = budget;
        _folder = directory;
        _ct = ct;
        _cipher = new AesGcm(_secret, 16);
    }

    public static Func<RowRecord,string> KeySelector(TableSyncConfig table)
    {
        var columns = TargetKey.Resolve(table);
        var order = columns.Select(k => table.Columns.FindIndex(c => string.Equals(c,k,StringComparison.OrdinalIgnoreCase))).ToArray();
        var legacy = order.Length == 1 && table.ResolvedSchema?.Columns.Single(c =>
            c.Name.Equals(columns[0], StringComparison.OrdinalIgnoreCase)).CanonicalType is CanonicalType.Int32 or CanonicalType.Int64;
        return row =>
        {
            if (legacy)
            {
                var value = long.Parse(ChangedKeyVerifier.KeyValue(row.Values[order[0]]), System.Globalization.CultureInfo.InvariantCulture);
                return (value ^ long.MinValue).ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
            }
            return System.Text.Json.JsonSerializer.Serialize(order.Select(i => ChangedKeyVerifier.KeyValue(row.Values[i])));
        };
    }

    public void Add(string key, byte[] bytes)
    {
        if (_sealed) throw new InvalidOperationException("audit_index_closed");
        _ct.ThrowIfCancellationRequested();
        var size = bytes.Length + key.Length * 2L + 128;
        if (size > _budget.MemoryBytes / 4) throw new InvalidOperationException("audit_row_too_large");
        if (_memory + size > _budget.MemoryBytes / 4) Flush();
        _memory += size;
        _buffer.Add(new(key,bytes));
        Count++;
    }

    private void Sort() => _buffer.Sort((x,y) => StringComparer.Ordinal.Compare(x.Key,y.Key));

    private void Flush()
    {
        Sort();
        _runs.Add(Write(_buffer));
        _buffer.Clear();
        _memory = 0;
    }

    private string Write(IEnumerable<ComparisonRow<string,byte[]>> rows)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, $"lw-{Guid.NewGuid():N}.spill");
        var file = ++_file;
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            using var writer = new BinaryWriter(stream);
            writer.Write(file);
            long ordinal = 0;
            var nonce = new byte[12];
            var tag = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(nonce, file);
            foreach (var row in rows)
            {
                _ct.ThrowIfCancellationRequested();
                var len = Encoding.UTF8.GetByteCount(row.Key);
                var plain = new byte[checked(len + row.Value.Length + 4)];
                BinaryPrimitives.WriteInt32LittleEndian(plain,len);
                Encoding.UTF8.GetBytes(row.Key,plain.AsSpan(4));
                row.Value.CopyTo(plain,4 + len);
                _budget.Reserve(plain.Length + 24L);
                BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(4),++ordinal);
                var encrypted = new byte[plain.Length];
                _cipher.Encrypt(nonce, plain, encrypted, tag);
                writer.Write(encrypted.Length);
                writer.Write(encrypted);
                writer.Write(tag);
            }
            writer.Write(0);
            writer.Write(ordinal);
            return path;
        }
        catch
        {
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
    }

    private IEnumerable<ComparisonRow<string,byte[]>> Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(nonce,reader.ReadInt32());
        long ordinal = 0;
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            var length = reader.ReadInt32();
            if (length == 0)
            {
                if (reader.ReadInt64() != ordinal || reader.BaseStream.Position != reader.BaseStream.Length)
                    throw new InvalidDataException("audit_spill_corrupt");
                yield break;
            }
            if (length < 4 || length > _budget.MemoryBytes)
                throw new InvalidDataException("audit_spill_corrupt");
            BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(4),++ordinal);
            var plain = new byte[length];
            _cipher.Decrypt(nonce,reader.ReadBytes(length),reader.ReadBytes(16),plain);
            var keyLength = BinaryPrimitives.ReadInt32LittleEndian(plain);
            yield return new(Encoding.UTF8.GetString(plain,4,keyLength),plain[(4+keyLength)..]);
        }
    }

    private IEnumerable<ComparisonRow<string,byte[]>> Merge(IEnumerable<string> names)
    {
        var streams = names.Select(n => Read(n).GetEnumerator()).ToList();
        var heap = new PriorityQueue<IEnumerator<ComparisonRow<string,byte[]>>,string>(StringComparer.Ordinal);
        try
        {
            foreach (var stream in streams)
                if (stream.MoveNext()) heap.Enqueue(stream,stream.Current.Key);
            while (heap.TryDequeue(out var stream,out _))
            {
                yield return stream.Current;
                if (stream.MoveNext()) heap.Enqueue(stream,stream.Current.Key);
            }
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
    }

    public IEnumerable<ComparisonRow<string,byte[]>> Sorted()
    {
        if (!_sealed)
        {
            if (_runs.Count == 0) Sort();
            else
            {
                if (_buffer.Count > 0) Flush();
                while (_runs.Count > 16)
                {
                    var inputs = _runs.Take(16).ToArray();
                    _runs.Add(Write(Merge(inputs)));
                    foreach (var name in inputs) File.Delete(name);
                    _runs.RemoveRange(0,16);
                }
            }
            _sealed = true;
        }
        long seen = 0;
        string? last = null;
        IEnumerable<ComparisonRow<string,byte[]>> rows = _runs.Count == 0 ? _buffer : Merge(_runs);
        foreach (var row in rows)
        {
            _ct.ThrowIfCancellationRequested();
            if (last != null && StringComparer.Ordinal.Compare(last,row.Key) >= 0)
                throw new InvalidOperationException("snapshot_duplicate_key");
            last = row.Key;
            seen++;
            yield return row;
        }
        if (seen != Count) throw new InvalidDataException("audit_spill_corrupt");
    }

    public void Dispose()
    {
        _cipher.Dispose();
        CryptographicOperations.ZeroMemory(_secret);
        foreach (var file in _runs) File.Delete(file);
    }
}
