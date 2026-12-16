using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed partial class SqliteStateStore : IMigrationInventory
{
    public async Task<MigrationInventory> ReadInventoryForMigrationAsync(string projectName, CancellationToken ct)
    {
        var options = new SqliteConnectionStringBuilder(_connectionString) { Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        if (!File.Exists(options.DataSource)) return new(false, [], 0, 0);
        await using var conn = new SqliteConnection(options.ToString());
        await conn.OpenAsync(ct);
        await using (var pragma = new SqliteCommand(SqliteSqlWriter.BusyTimeout, conn))
        {
            await pragma.ExecuteNonQueryAsync(ct);
        }
        using var tx = conn.BeginTransaction(deferred: true);
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<MigrationPosition>();
        using (var cmd = new SqliteCommand(SqliteSqlWriter.MigrationTables, conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) tables.Add(reader.GetString(0));
        }
        SqliteCommand Create(string sql)
        {
            var cmd = new SqliteCommand(sql, conn, tx);
            cmd.Parameters.AddWithValue("$project", projectName);
            return cmd;
        }
        if (tables.Contains("sync_watermarks"))
        {
            using var cmd = Create(SqliteSqlWriter.MigrationLegacy);
            await using var cursor = await cmd.ExecuteReaderAsync(ct);
            while (await cursor.ReadAsync(ct))
                entries.Add(new(cursor.GetString(0), null, null, cursor.IsDBNull(1) ? null : DateTimeOffset.Parse(cursor.GetString(1)),
                    cursor.IsDBNull(2) ? null : cursor.GetInt64(2).ToString(System.Globalization.CultureInfo.InvariantCulture), false));
        }
        if (tables.Contains("pipeline_versions"))
        {
            using var cmd = Create(SqliteSqlWriter.MigrationPositions);
            await using var cursor = await cmd.ExecuteReaderAsync(ct);
            while (await cursor.ReadAsync(ct))
            {
                var watermark = Decode<SyncWatermark>(cursor.GetString(3));
                entries.Add(new(cursor.GetString(0), cursor.GetString(1), cursor.GetString(2),
                    watermark.LastUpdateTime, watermark.LastSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    watermark.Position is not null));
            }
        }
        async Task<int> Count(string table, string sql)
        {
            if (!tables.Contains(table)) return 0;
            using var cmd = Create(sql);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        }
        return new(true, entries, await Count("transfer_batches", SqliteSqlWriter.MigrationBatches),
            await Count("pending_operations", SqliteSqlWriter.MigrationPending));
    }
}
