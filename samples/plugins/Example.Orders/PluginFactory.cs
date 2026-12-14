using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace Example.Orders;

public sealed class PluginFactory : IPluginFactory
{
    public IReadOnlyList<IProvider> Providers { get; } = [new OrdersSource()];
}

public sealed class OrdersSource : ISourceConnector
{
    public ProviderDescriptor Descriptor { get; } = new("example.orders.ndjson", "source", 1, 1,
        ["describe", "preview", "full", "orderedSequence", "appendOnly"],
        [new PluginField("Path", "path", "订单文件", "Orders file", Required: true)],
        "订单文件", "NDJSON orders");

    public ISourceSession Open(PluginConnection connection)
    {
        var path = connection.Options.GetProperty("Path").GetString()!;
        return new OrdersSession(Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path) : Path.GetFullPath(path, connection.BaseDirectory));
    }
}

/// <summary>The source position binds both the last order ID and the immutable NDJSON prefix.</summary>
internal sealed class OrdersSession(string path) : ISourceSession
{
    private sealed record Boundary(long Sequence, string Hash)
    {
        public static Boundary? Parse(string? token)
        {
            if (token is null) return null;
            var parts = token.Split(':');
            if (parts.Length != 3 || parts[0] != "v1" || parts[2].Length != 64 ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw new InvalidDataException("orders_position_invalid");
            return new Boundary(id, parts[2]);
        }

        public void Verify(IncrementalHash hash)
        {
            if (Convert.ToHexStringLower(hash.GetCurrentHash()) != Hash)
                throw new InvalidDataException("orders_prefix_changed");
        }
    }

    public Task TestConnectionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        return Task.CompletedTask;
    }

    public Task<TableSchema> DescribeAsync(string table, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ColumnSchema[] columns =
        [
            new("order_id", CanonicalType.Int64, "int64", false, IsPrimaryKey: true),
            new("status", CanonicalType.String, "string", false)
        ];
        var signature = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(columns));
        return Task.FromResult(new TableSchema(null, table, columns, Convert.ToHexStringLower(signature)));
    }

    public async Task<string?> CaptureAsync(string table, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long last = 0;
        await foreach (var row in Scan(hash, ct)) last = row.Id;
        return FormattableString.Invariant($"v1:{last}:{Convert.ToHexStringLower(hash.GetHashAndReset())}");
    }

    private async IAsyncEnumerable<(long Id, string Status)> Scan(IncrementalHash hash,
        [EnumeratorCancellation] CancellationToken ct)
    {
        long expected = 1;
        var utf8 = new UTF8Encoding(false, true);
        await foreach (var line in File.ReadLinesAsync(path, utf8, ct))
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var id = doc.RootElement.GetProperty("order_id").GetInt64();
            var status = doc.RootElement.GetProperty("status").GetString();
            if (id != expected++ || status is null) throw new InvalidDataException("orders_sequence_invalid");
            hash.AppendData(utf8.GetBytes(line));
            hash.AppendData([10]);
            yield return (id, status);
        }
    }

    public async IAsyncEnumerable<SourceItem> ReadAsync(string table, SourceRange range,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (range.Day is not null || range.Mode == SyncMode.PartitionRebuild)
            throw new NotSupportedException("orders_partition_unsupported");
        var after = range.Mode == SyncMode.Full ? null : Boundary.Parse(range.After);
        var through = Boundary.Parse(range.Through);
        if (through is not null && (after?.Sequence ?? 0) > through.Sequence)
            throw new InvalidDataException("orders_truncated");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (after?.Sequence == 0) after.Verify(hash);
        long last = 0;
        if (through?.Sequence != 0)
        {
            await foreach (var row in Scan(hash, ct))
            {
                last = row.Id;
                if (last == after?.Sequence) after.Verify(hash);
                if (last > (after?.Sequence ?? 0) && (range.Limit is null || last - (after?.Sequence ?? 0) <= range.Limit))
                    yield return new SourceItem(new RowRecord([row.Id, row.Status], WatermarkSequence: row.Id));
                if (last == through?.Sequence) break;
            }
        }
        if (last < after?.Sequence || through is not null && last != through.Sequence)
            throw new InvalidDataException("orders_truncated");
        through?.Verify(hash);
        ct.ThrowIfCancellationRequested();
        yield return new SourceItem(null, true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
