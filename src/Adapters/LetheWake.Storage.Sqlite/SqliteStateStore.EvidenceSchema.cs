using System.Globalization;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

/// <summary>
/// Idempotent, transaction-bound evidence-schema migration and the database-level write fence that stops
/// a pre-W1 host (or any other writer that does not opt in) from mutating a migrated state database.
/// All statements live in <see cref="SqliteSqlWriter"/>; this file only sequences and verifies them.
/// </summary>
public sealed partial class SqliteStateStore
{
    private static readonly string[] s_evidenceTableNames =
    [
        "batch_evidence_schema", "batch_evidence", "batch_evidence_streams", "batch_evidence_idempotency"
    ];

    private static readonly string[] s_evidenceIndexNames =
    [
        "batch_evidence_by_label", "batch_evidence_by_pipeline", "batch_evidence_by_stream",
        "batch_evidence_version_unique"
    ];

    private static readonly string[] s_evidenceTriggerNames =
    [
        "batch_evidence_reject_update", "batch_evidence_reject_delete",
        "batch_evidence_idempotency_reject_update", "batch_evidence_idempotency_reject_delete",
        "batch_evidence_streams_reject_delete"
    ];

    private static readonly string[] s_legacyBatchColumns =
    [
        "project", "pipeline", "mapping", "target", "label", "temporary", "data", "open"
    ];

    private static readonly string[] s_streamBatchKeyColumns =
    [
        "project", "pipeline", "mapping", "target", "label"
    ];

    private static IEnumerable<string> EvidenceObjectNames()
    {
        foreach (var name in s_evidenceTableNames)
        {
            yield return name;
        }

        foreach (var name in s_evidenceIndexNames)
        {
            yield return name;
        }

        foreach (var name in s_evidenceTriggerNames)
        {
            yield return name;
        }

        foreach (var table in SqliteSqlWriter.EvidenceFenceTables)
        {
            yield return FenceTriggerName(table, "insert");
            yield return FenceTriggerName(table, "update");
            yield return FenceTriggerName(table, "delete");
        }
    }

    private static string FenceTriggerName(string table, string action) => $"lw_w1_fence_{table}_{action}";

    /// <summary>
    /// Called from <see cref="InitializeAsync"/> inside its single IMMEDIATE transaction. On a fresh or
    /// pre-W1 database it upgrades to the evidence schema exactly once; on an already migrated database it
    /// only verifies the schema (idempotent). Any partial, newer or otherwise unsafe state is refused with
    /// a machine-readable error and the enclosing transaction rolls back untouched data.
    /// </summary>
    private async Task EnsureEvidenceSchemaAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        var objects = await ReadSchemaObjectsAsync(conn, tx, ct);
        var hasAnyEvidenceObject = EvidenceObjectNames().Any(objects.ContainsKey);

        if (!objects.ContainsKey("batch_evidence_schema"))
        {
            if (hasAnyEvidenceObject)
            {
                throw new InvalidOperationException("evidence_schema_partial_state");
            }

            var preMigrationVersion = await ScalarLongAsync(conn, tx, SqliteSqlWriter.EvidenceReadUserVersion, ct);
            if (preMigrationVersion != 0)
            {
                throw new InvalidOperationException("evidence_schema_unsupported_database_version");
            }

            await PrepareTransferBatchesForVersioningAsync(conn, tx, objects, ct);

            await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceSchema, ct);
            await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceAppendOnlyTriggers, ct);
            await WriteFenceTriggersAsync(conn, tx, ct);

            await using (var marker = new SqliteCommand(SqliteSqlWriter.EvidenceWriteSchemaVersion, conn, tx))
            {
                marker.Parameters.AddWithValue("$applied", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await marker.ExecuteNonQueryAsync(ct);
            }

            await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceWriteUserVersion, ct);
            SqliteEvidenceFaults.Trigger(SqliteEvidenceFaults.BeforeMigrationCommit);
            return;
        }

        var recordedVersion = await ScalarNullableLongAsync(conn, tx, SqliteSqlWriter.EvidenceSchemaVersion, ct);
        if (recordedVersion is null)
        {
            throw new InvalidOperationException("evidence_schema_missing_version");
        }

        if (recordedVersion != 1)
        {
            throw new InvalidOperationException(recordedVersion > 1
                ? "evidence_schema_unsupported_version"
                : "evidence_schema_unknown_version");
        }

        var userVersion = await ScalarLongAsync(conn, tx, SqliteSqlWriter.EvidenceReadUserVersion, ct);
        if (userVersion != 1)
        {
            throw new InvalidOperationException("evidence_schema_header_version_mismatch");
        }

        VerifyEvidenceSchemaObjects(objects);

        var columns = await ReadTableColumnsAsync(conn, tx, SqliteSqlWriter.EvidenceBatchesTableInfo, ct);
        if (!IsStreamScopedBatchKey(columns))
        {
            throw new InvalidOperationException("evidence_schema_batches_key_not_migrated");
        }
    }

    private static void VerifyEvidenceSchemaObjects(Dictionary<string, string> objects)
    {
        foreach (var name in s_evidenceTableNames)
        {
            if (!objects.TryGetValue(name, out var type) || !type.Equals("table", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("evidence_schema_incomplete_table");
            }
        }

        foreach (var name in s_evidenceIndexNames)
        {
            if (!objects.TryGetValue(name, out var type) || !type.Equals("index", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("evidence_schema_incomplete_index");
            }
        }

        foreach (var name in s_evidenceTriggerNames)
        {
            if (!objects.TryGetValue(name, out var type) || !type.Equals("trigger", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("evidence_schema_incomplete_trigger");
            }
        }

        foreach (var table in SqliteSqlWriter.EvidenceFenceTables)
        {
            foreach (var action in new[] { "insert", "update", "delete" })
            {
                var name = FenceTriggerName(table, action);
                if (!objects.TryGetValue(name, out var type) || !type.Equals("trigger", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("evidence_schema_incomplete_fence");
                }
            }
        }
    }

    private static async Task WriteFenceTriggersAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        foreach (var table in SqliteSqlWriter.EvidenceFenceTables)
        {
            foreach (var action in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var sql = string.Format(
                    CultureInfo.InvariantCulture,
                    SqliteSqlWriter.EvidenceFenceTriggerTemplate,
                    table,
                    action.ToLowerInvariant(),
                    action);
                await RunSqlAsync(conn, tx, sql, ct);
            }
        }
    }

    private static async Task PrepareTransferBatchesForVersioningAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, string> objects,
        CancellationToken ct)
    {
        if (!objects.TryGetValue("transfer_batches", out var batchType) ||
            !batchType.Equals("table", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("evidence_migration_missing_transfer_batches");
        }

        var columns = await ReadTableColumnsAsync(conn, tx, SqliteSqlWriter.EvidenceBatchesTableInfo, ct);
        var columnNames = columns.Select(column => column.Name).ToArray();
        if (columnNames.Length != s_legacyBatchColumns.Length ||
            s_legacyBatchColumns.Any(expected => !columnNames.Contains(expected, StringComparer.OrdinalIgnoreCase)))
        {
            // An unknown shape could hold data we cannot reproduce; never silently rebuild or drop it.
            throw new InvalidOperationException("evidence_migration_unsupported_transfer_batches_columns");
        }

        if (IsStreamScopedBatchKey(columns))
        {
            return;
        }

        if (!IsLegacyLabelOnlyBatchKey(columns))
        {
            throw new InvalidOperationException("evidence_migration_unsupported_transfer_batches_key");
        }

        var triggerCount = await ScalarLongAsync(conn, tx, SqliteSqlWriter.EvidenceBatchesTriggerCount, ct);
        if (triggerCount != 0)
        {
            throw new InvalidOperationException("evidence_migration_refuses_transfer_batches_triggers");
        }

        await using (var indexes = new SqliteCommand(SqliteSqlWriter.EvidenceBatchesIndexes, conn, tx))
        await using (var reader = await indexes.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var name = reader.GetString(0);
                if (name.Equals("active_batches", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("sqlite_autoindex_transfer_batches", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                throw new InvalidOperationException("evidence_migration_refuses_transfer_batches_indexes");
            }
        }

        // Rebuild in place inside the caller's transaction: copy every row (NULL key columns collapse to
        // the empty string exactly as the new composite key needs; duplicate labels cannot occur because the
        // old label was the primary key, and a normalized duplicate fails the insert and rolls back all of it).
        await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceCreateBatchesRebuild, ct);
        await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceCopyBatchesRebuild, ct);
        await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceDropOldBatches, ct);
        await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceRenameBatchesRebuild, ct);
        await RunSqlAsync(conn, tx, SqliteSqlWriter.EvidenceActiveBatchesIndex, ct);

        var migrated = await ReadTableColumnsAsync(conn, tx, SqliteSqlWriter.EvidenceBatchesTableInfo, ct);
        if (!IsStreamScopedBatchKey(migrated))
        {
            throw new InvalidOperationException("evidence_migration_batches_key_not_migrated");
        }
    }

    private static bool IsStreamScopedBatchKey(IReadOnlyList<EvidenceColumn> columns)
    {
        var primary = columns
            .Where(column => column.PrimaryKeyOrdinal > 0)
            .OrderBy(column => column.PrimaryKeyOrdinal)
            .Select(column => column.Name.ToLowerInvariant())
            .ToArray();
        return primary.SequenceEqual(s_streamBatchKeyColumns, StringComparer.Ordinal);
    }

    private static bool IsLegacyLabelOnlyBatchKey(IReadOnlyList<EvidenceColumn> columns)
    {
        var primary = columns
            .Where(column => column.PrimaryKeyOrdinal > 0)
            .OrderBy(column => column.PrimaryKeyOrdinal)
            .Select(column => column.Name.ToLowerInvariant())
            .ToArray();
        return primary.Length == 1 && primary[0] == "label";
    }

    private static async Task<Dictionary<string, string>> ReadSchemaObjectsAsync(
        SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        var objects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceSchemaObjects, conn, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            objects[reader.GetString(1)] = reader.GetString(0);
        }

        return objects;
    }

    private static async Task<List<EvidenceColumn>> ReadTableColumnsAsync(
        SqliteConnection conn, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        var columns = new List<EvidenceColumn>();
        await using var cmd = new SqliteCommand(sql, conn, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            columns.Add(new EvidenceColumn(reader.GetString(1), reader.GetInt32(5)));
        }

        return columns;
    }

    private static async Task<long> ScalarLongAsync(
        SqliteConnection conn, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(sql, conn, tx);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<long?> ScalarNullableLongAsync(
        SqliteConnection conn, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(sql, conn, tx);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task RunSqlAsync(
        SqliteConnection conn, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record EvidenceColumn(string Name, int PrimaryKeyOrdinal);
}