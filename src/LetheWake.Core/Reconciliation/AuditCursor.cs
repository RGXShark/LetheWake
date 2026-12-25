using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Core.Security;

namespace LetheWake.Core.Reconciliation;

// Only sealed snapshots can be resumed. A partial database cursor is never
// spliced onto a new snapshot after reconnection.
internal sealed record AuditPosition(string Id, DateTimeOffset Started, long Left, long Right,
    long SourceCount, long TargetCount, ComparisonResult Counts, byte[] Salt,
    Dictionary<DifferenceKind,List<AuditEntry>> Pages, Dictionary<DifferenceKind,long> Numbers,
    long Reserved);

internal sealed class AuditCursor : IDisposable
{
    private readonly string _folder;
    private readonly string _path;
    private readonly byte[] _key;
    private readonly ComparisonBudget _budget;
    private readonly CancellationToken _token;
    private readonly long[] _offset = new long[2];
    public AuditPosition? Saved { get; private set; }

    public AuditCursor(string folder, string binding, ComparisonBudget budget, CancellationToken token)
    {
        _folder = folder;
        _path = Path.Combine(folder, "cursor.bin");
        _budget = budget;
        _token = token;
        var exists = File.Exists(_path);
        _key = LocalCredentialStore.AuditKey(binding, !exists);
        if (!exists) return;
        var data = File.ReadAllBytes(_path);
        if (data.Length < 28) throw new InvalidDataException("audit_cursor_corrupt");
        var plain = new byte[data.Length - 28];
        using var cipher = new AesGcm(_key, 16);
        cipher.Decrypt(data.AsSpan(0,12),data.AsSpan(28),data.AsSpan(12,16),plain);
        Saved = JsonSerializer.Deserialize<AuditPosition>(plain) ?? throw new InvalidDataException("audit_cursor_corrupt");
        _offset[0] = Saved.Left;
        _offset[1] = Saved.Right;
        budget.Reserve(Saved.Reserved);
    }

    private string FileName(string id, int side) => Path.Combine(_folder, id, $"image-{side}.bin");

    private AesGcm Cipher(string id, int side)
    {
        var key = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{id}/{side}"));
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void Seal(string id, int side, SortedRowIndex rows, MergePacer pacing)
    {
        using var cipher = Cipher(id,side);
        using var file = new FileStream(FileName(id,side),FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(file);
        var nonce = new byte[12];
        var tag = new byte[16];
        long index = 0;
        foreach (var row in rows.Sorted())
        {
            _token.ThrowIfCancellationRequested();
            if ((index & 4095) == 0) pacing.YieldIfBusy(_token);
            var size = Encoding.UTF8.GetByteCount(row.Key);
            var payload = new byte[checked(4 + size + row.Value.Length)];
            _budget.Reserve(payload.Length + 20L);
            BinaryPrimitives.WriteInt32LittleEndian(payload,size);
            Encoding.UTF8.GetBytes(row.Key,payload.AsSpan(4));
            row.Value.CopyTo(payload,4 + size);
            BinaryPrimitives.WriteInt64LittleEndian(nonce,++index);
            cipher.Encrypt(nonce,payload,payload,tag);
            writer.Write(payload.Length);
            writer.Write(tag);
            writer.Write(payload);
        }
        file.Flush(true);
    }

    public IEnumerable<ComparisonRow<string,byte[]>> Read(int side)
    {
        var position = Saved!;
        using var cipher = Cipher(position.Id,side);
        using var stream = File.OpenRead(FileName(position.Id,side));
        using var reader = new BinaryReader(stream);
        stream.Position = _offset[side];
        long index = side == 0 ? position.Counts.SourceRows : position.Counts.TargetRows;
        var count = side == 0 ? position.SourceCount : position.TargetCount;
        var nonce = new byte[12];
        while (index < count)
        {
            _token.ThrowIfCancellationRequested();
            _offset[side] = stream.Position;
            var length = reader.ReadInt32();
            if (length < 4 || length > _budget.MemoryBytes) throw new InvalidDataException("audit_cursor_corrupt");
            var tag = reader.ReadBytes(16);
            var payload = reader.ReadBytes(length);
            BinaryPrimitives.WriteInt64LittleEndian(nonce,++index);
            cipher.Decrypt(nonce,payload,tag,payload);
            int keySize = BinaryPrimitives.ReadInt32LittleEndian(payload);
            yield return new(Encoding.UTF8.GetString(payload,4,keySize),payload[(4+keySize)..]);
        }
        _offset[side] = stream.Position;
        if (stream.Position != stream.Length) throw new InvalidDataException("audit_cursor_corrupt");
    }

    public void Save(AuditPosition next)
    {
        next = next with { Left = _offset[0], Right = _offset[1], Reserved = _budget.SpillBytes };
        var plain = JsonSerializer.SerializeToUtf8Bytes(next);
        var blob = new byte[plain.Length + 28];
        RandomNumberGenerator.Fill(blob.AsSpan(0,12));
        using var cipher = new AesGcm(_key,16);
        cipher.Encrypt(blob.AsSpan(0,12),plain,blob.AsSpan(28),blob.AsSpan(12,16));
        using (var file = File.Create(_path + ".tmp"))
        {
            file.Write(blob);
            file.Flush(true);
        }
        File.Move(_path + ".tmp",_path,true);
        Saved = next;
    }

    public void Complete(string id)
    {
        File.Delete(_path);
        File.Delete(FileName(id,0));
        File.Delete(FileName(id,1));
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_key);
}
