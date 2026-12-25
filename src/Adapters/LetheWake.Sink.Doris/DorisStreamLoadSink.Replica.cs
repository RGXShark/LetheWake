using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using MySqlConnector;

namespace LetheWake.Sink.Doris;

public sealed partial class DorisStreamLoadSink : IReplicaTarget, IVerificationReader
{
    public async Task CreateReplicaAsync(DorisSinkConfig sink, TableSyncConfig table, TableSchema schema,
        string? previous, bool singleReplica, CancellationToken ct)
    {
        try
        {
            await ExecuteDorisNonQueryAsync(sink, ReplicaSqlWriter.Create(sink.Database, table, schema, singleReplica), ct);
        }
        catch (MySqlException ex) when (!singleReplica &&
            ex.Message.Contains("replication num should be less than the number of available backends", StringComparison.OrdinalIgnoreCase))
        {
            // Never lower redundancy on retry. A lab operator can explicitly request one copy.
            throw new InvalidOperationException("snapshot_replication_unavailable", ex);
        }
        if (previous != null)
            await ExecuteDorisNonQueryAsync(sink, ReplicaSqlWriter.Copy(sink.Database, table, previous), ct);
    }

    public IAsyncEnumerable<RowRecord> ReadKeysAsync(DorisSinkConfig sink, TableSyncConfig table,
        IReadOnlyList<string[]> keys, CancellationToken ct) =>
        ReadStoredAsync(sink, VerificationSqlWriter.Read(sink.Database, table, keys), ct);

    public IAsyncEnumerable<RowRecord> ScanAsync(DorisSinkConfig sink, TableSyncConfig table, CancellationToken ct) =>
        ReadStoredAsync(sink, VerificationSqlWriter.Read(sink.Database, table, null), ct);

    public IAsyncEnumerable<RowRecord> ReadReplicaAsync(DorisSinkConfig sink, TableSyncConfig table, CancellationToken ct) =>
        ReadStoredAsync(sink, ReplicaSqlWriter.ReadStored(sink.Database, table), ct);

    private static async IAsyncEnumerable<RowRecord> ReadStoredAsync(DorisSinkConfig sink, SqlStatement statement,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, statement, sink.HttpTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var values = new object?[reader.FieldCount];
            for (int i = 0; i < values.Length; i++)
            {
                if (reader.IsDBNull(i)) continue;
                values[i] = reader.GetDataTypeName(i).StartsWith("DECIMAL", StringComparison.OrdinalIgnoreCase)
                    ? reader.GetMySqlDecimal(i).ToString() : reader.GetValue(i);
            }
            yield return new RowRecord(values);
        }
    }

    public async Task<string?> ReplicaViewAsync(DorisSinkConfig sink, string view, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, ReplicaSqlWriter.Definition(sink.Database, view), sink.HttpTimeoutSeconds);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public Task PublishReplicaAsync(DorisSinkConfig sink, string view, TableSyncConfig table,
        bool initial, CancellationToken ct) =>
        ExecuteDorisNonQueryAsync(sink, ReplicaSqlWriter.Publish(sink.Database, view, table, initial), ct);
}
