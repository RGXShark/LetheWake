using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace Example.Audit;

public sealed class PluginFactory : IPluginFactory
{
    public IReadOnlyList<IProvider> Providers { get; } = [new AuditSink()];
}

public sealed class AuditSink : ISinkConnector
{
    public ProviderDescriptor Descriptor { get; } = new("example.audit.ledger", "sink", 1, 1,
        ["write", "verify", "appendOnly"],
        [new PluginField("Directory", "directory", "账本目录", "Ledger directory", Required: true)],
        "文件账本", "File ledger");

    public IWriteSession Open(PluginConnection connection)
    {
        var directory = connection.Options.GetProperty("Directory").GetString()!;
        return new LedgerSession(Path.IsPathFullyQualified(directory)
            ? Path.GetFullPath(directory) : Path.GetFullPath(directory, connection.BaseDirectory));
    }
}

internal sealed class LedgerEncoder(IReadOnlyList<string> columns) : IBatchEncoder
{
    private ArrayBufferWriter<byte> _buffer = new();
    public int WrittenBytes => _buffer.WrittenCount;

    public void AppendRow(RowRecord row)
    {
        if (row.Operation != RowOperation.Upsert || columns.Count != row.Values.Length)
            throw new InvalidDataException("ledger_row_invalid");
        using var writer = new Utf8JsonWriter(_buffer);
        writer.WriteStartObject();
        for (var i = 0; i < columns.Count; i++)
        {
            writer.WritePropertyName(columns[i]);
            JsonSerializer.Serialize(writer, row.Values[i]);
        }
        writer.WriteEndObject();
        writer.Flush();
        _buffer.Write("\n"u8);
    }

    public IEncodedBatch Detach()
    {
        var batch = new OwnedBytes(_buffer.WrittenMemory);
        _buffer = new ArrayBufferWriter<byte>();
        return batch;
    }

    public void Dispose() => _buffer.Clear();

    private sealed class OwnedBytes(ReadOnlyMemory<byte> data) : IEncodedBatch
    {
        public ReadOnlyMemory<byte> Memory { get; private set; } = data;
        public void Dispose() => Memory = ReadOnlyMemory<byte>.Empty;
    }
}

/// <summary>
/// A small conformance target, not a production file store. Immutable orders and their
/// logical write receipts are published together in one atomically replaced snapshot.
/// </summary>
internal sealed class LedgerSession(string root) : IWriteSession
{
    private sealed record Batch(string Digest, long[] Keys);
    private sealed record Ledger(Dictionary<long, JsonElement> Rows, Dictionary<string, Batch> Batches);

    public Task TestConnectionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(root)) throw new IOException("ledger_directory_invalid");
        return Task.CompletedTask;
    }

    public IBatchEncoder CreateEncoder(IReadOnlyList<string> columns)
    {
        if (!columns.Contains("order_id", StringComparer.Ordinal) ||
            columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
            throw new InvalidOperationException("ledger_columns_invalid");
        return new LedgerEncoder(columns.ToArray());
    }

    private string Folder(string table)
    {
        if (string.IsNullOrWhiteSpace(table) || table.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("ledger_table_invalid");
        return Path.Combine(root, table);
    }

    private static async Task<Ledger> ReadAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<Ledger>(stream, cancellationToken: ct)
                ?? throw new InvalidDataException("ledger_snapshot_invalid");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Ledger([], []);
        }
    }

    private static WriteReceipt Receipt(Ledger ledger, string table, string label)
    {
        if (!ledger.Batches.TryGetValue(label, out var batch))
            return new WriteReceipt(label, table, LoadState.Pending, null, null, Code: "ledger_unknown");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var key in batch.Keys)
        {
            if (!ledger.Rows.TryGetValue(key, out var row) || row.GetProperty("order_id").GetInt64() != key)
                throw new InvalidDataException("ledger_order_missing");
            digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(row));
            digest.AppendData([10]);
        }
        if (Convert.ToHexStringLower(digest.GetHashAndReset()) != batch.Digest)
            throw new InvalidDataException("ledger_receipt_mismatch");
        return new WriteReceipt(label, table, LoadState.Visible, batch.Keys.Length, 0, batch.Keys.Length, 0,
            TransactionId: batch.Digest);
    }

    public async Task<WriteReceipt> QueryAsync(string targetTable, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ledger = await ReadAsync(Path.Combine(Folder(targetTable), "ledger.json"), ct);
        return Receipt(ledger, targetTable, label);
    }

    public async Task<WriteReceipt> WriteAsync(WriteRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.TemporaryPartition is not null || request.ExpectedRows <= 0 || string.IsNullOrWhiteSpace(request.Label) ||
            request.Digest != Convert.ToHexStringLower(SHA256.HashData(request.Payload.Span)))
            throw new InvalidDataException("ledger_request_invalid");

        var folder = Folder(request.TargetTable);
        Directory.CreateDirectory(folder);
        await using var exclusive = new FileStream(Path.Combine(folder, ".write.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        var file = Path.Combine(folder, "ledger.json");
        var ledger = await ReadAsync(file, ct);
        if (ledger.Batches.TryGetValue(request.Label, out var prior))
        {
            if (prior.Digest != request.Digest || prior.Keys.Length != request.ExpectedRows)
                throw new InvalidDataException("ledger_label_conflict");
            return Receipt(ledger, request.TargetTable, request.Label);
        }

        var remaining = request.Payload;
        var keys = new List<long>();
        while (!remaining.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            var length = remaining.Span.IndexOf((byte)10);
            if (length < 1) throw new InvalidDataException("ledger_encoding_invalid");
            using var row = JsonDocument.Parse(remaining[..length], new JsonDocumentOptions { AllowDuplicateProperties = false });
            var id = row.RootElement.GetProperty("order_id").GetInt64();
            if (ledger.Rows.TryGetValue(id, out var existing) && !JsonElement.DeepEquals(row.RootElement, existing))
                throw new InvalidDataException("ledger_immutable_order_changed");
            ledger.Rows.TryAdd(id, row.RootElement.Clone());
            keys.Add(id);
            remaining = remaining[(length + 1)..];
        }
        if (keys.Count != request.ExpectedRows || keys.Distinct().Count() != keys.Count)
            throw new InvalidDataException("ledger_count_mismatch");
        ledger.Batches.Add(request.Label, new Batch(request.Digest, keys.ToArray()));
        var proof = Receipt(ledger, request.TargetTable, request.Label);
        var staging = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, ledger, cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(staging, file, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
        return proof;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
