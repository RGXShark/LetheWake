using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed class SqliteStateStore : IStateStore
{
    private readonly string _connectionString;
    private readonly string _lockDirectory;

    public SqliteStateStore(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _lockDirectory = Path.Combine(directory ?? Path.GetTempPath(), ".lethewake.locks");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public ValueTask<IAsyncDisposable?> TryAcquireTableLockAsync(
        string projectName,
        string tableName,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_lockDirectory);

        var keyHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{projectName}\0{tableName}")));
        var lockPath = Path.Combine(_lockDirectory, $"{keyHash[..24]}.lock");

        try
        {
            // Keep the 0-byte lock file persistent (never DeleteOnClose) so Linux flock() always locks
            // the same inode across competing processes instead of racing on unlinked/recreated paths.
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1);
            return ValueTask.FromResult<IAsyncDisposable?>(new FileLockHandle(stream));
        }
        catch (IOException)
        {
            return ValueTask.FromResult<IAsyncDisposable?>(null);
        }
        catch (UnauthorizedAccessException)
        {
            return ValueTask.FromResult<IAsyncDisposable?>(null);
        }
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        const string ddl = """
            CREATE TABLE IF NOT EXISTS sync_watermarks (
                project_name       TEXT NOT NULL,
                table_name         TEXT NOT NULL,
                last_update_time   TEXT NULL,
                last_sequence      INTEGER NULL,
                updated_at_utc     TEXT NOT NULL,
                schema_fingerprint TEXT NULL,
                PRIMARY KEY (project_name, table_name)
            );

            CREATE TABLE IF NOT EXISTS sync_run_history (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                table_name       TEXT NOT NULL,
                mode             TEXT NOT NULL,
                started_at_utc   TEXT NOT NULL,
                finished_at_utc  TEXT NOT NULL,
                rows_read        INTEGER NOT NULL,
                rows_loaded      INTEGER NOT NULL,
                batches_sent     INTEGER NOT NULL,
                bytes_sent       INTEGER NOT NULL,
                succeeded        INTEGER NOT NULL,
                error_message    TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS inspection_history (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                table_name       TEXT NOT NULL,
                from_day         TEXT NOT NULL,
                to_day           TEXT NOT NULL,
                checked_at_utc   TEXT NOT NULL,
                mismatch_count   INTEGER NOT NULL,
                healed_count     INTEGER NOT NULL,
                details_json     TEXT NOT NULL,
                succeeded        INTEGER NOT NULL,
                error_message    TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS wide_table_run_history (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                wide_table_name  TEXT NOT NULL,
                action           TEXT NOT NULL,
                started_at_utc   TEXT NOT NULL,
                finished_at_utc  TEXT NOT NULL,
                succeeded        INTEGER NOT NULL,
                message          TEXT NULL,
                error_message    TEXT NULL
            );
            """;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync(ct);

        await EnsureSchemaFingerprintColumnAsync(conn, ct);
    }

    public async Task<SyncWatermark?> GetWatermarkAsync(string projectName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT last_update_time, last_sequence, updated_at_utc, schema_fingerprint
            FROM sync_watermarks
            WHERE project_name = $project AND table_name = $table
            """;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("$project", projectName);
        cmd.Parameters.AddWithValue("$table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        DateTimeOffset? lastUpdate = reader.IsDBNull(0) ? null : DateTimeOffset.Parse(reader.GetString(0));
        long? lastSeq = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        var updatedAt = DateTimeOffset.Parse(reader.GetString(2));
        var fingerprint = reader.IsDBNull(3) ? null : reader.GetString(3);
        return new SyncWatermark(lastUpdate, lastSeq, updatedAt, fingerprint);
    }

    public async Task<IReadOnlyList<StoredWatermarkEntry>> GetAllWatermarksAsync(string projectName, CancellationToken ct)
    {
        const string sql = """
            SELECT table_name, last_update_time, last_sequence, updated_at_utc, schema_fingerprint
            FROM sync_watermarks
            WHERE project_name = $project
            ORDER BY table_name
            """;

        var list = new List<StoredWatermarkEntry>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("$project", projectName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var tableName = reader.GetString(0);
            DateTimeOffset? lastUpdate = reader.IsDBNull(1) ? null : DateTimeOffset.Parse(reader.GetString(1));
            long? lastSeq = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            var updatedAt = DateTimeOffset.Parse(reader.GetString(3));
            var fp = reader.IsDBNull(4) ? null : reader.GetString(4);
            list.Add(new StoredWatermarkEntry(projectName, tableName, new SyncWatermark(lastUpdate, lastSeq, updatedAt, fp)));
        }

        return list;
    }

    public async Task<IReadOnlyList<SyncRunReport>> GetRecentSyncReportsAsync(string? tableName, int limit, CancellationToken ct)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        var sql = string.IsNullOrWhiteSpace(tableName)
            ? """
              SELECT table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message
              FROM sync_run_history
              ORDER BY id DESC
              LIMIT $limit
              """
            : """
              SELECT table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message
              FROM sync_run_history
              WHERE table_name = $table
              ORDER BY id DESC
              LIMIT $limit
              """;

        var list = new List<SyncRunReport>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            cmd.Parameters.AddWithValue("$table", tableName);
        }

        cmd.Parameters.AddWithValue("$limit", boundedLimit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var mode = Enum.TryParse<SyncMode>(reader.GetString(1), true, out var parsed) ? parsed : SyncMode.Incremental;
            list.Add(new SyncRunReport(
                reader.GetString(0),
                mode,
                DateTimeOffset.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3)),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.GetInt32(8) != 0,
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return list;
    }

    public async Task<IReadOnlyList<InspectionReport>> GetRecentInspectionReportsAsync(string? tableName, int limit, CancellationToken ct)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        var sql = string.IsNullOrWhiteSpace(tableName)
            ? """
              SELECT table_name, from_day, to_day, checked_at_utc, details_json, succeeded, error_message
              FROM inspection_history
              ORDER BY id DESC
              LIMIT $limit
              """
            : """
              SELECT table_name, from_day, to_day, checked_at_utc, details_json, succeeded, error_message
              FROM inspection_history
              WHERE table_name = $table
              ORDER BY id DESC
              LIMIT $limit
              """;

        var list = new List<InspectionReport>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            cmd.Parameters.AddWithValue("$table", tableName);
        }

        cmd.Parameters.AddWithValue("$limit", boundedLimit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var detailsJson = reader.GetString(4);
            var details = JsonSerializer.Deserialize<InspectionDetailsDto>(detailsJson);
            list.Add(new InspectionReport(
                reader.GetString(0),
                DateOnly.Parse(reader.GetString(1)),
                DateOnly.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3)),
                details?.Mismatches ?? [],
                details?.HealedPartitions ?? [],
                reader.GetInt32(5) != 0,
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return list;
    }

    private sealed record InspectionDetailsDto(
        List<PartitionDiff>? Mismatches,
        List<DateOnly>? HealedPartitions);

    public async Task SaveWatermarkAsync(string projectName, string tableName, SyncWatermark watermark, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO sync_watermarks
                (project_name, table_name, last_update_time, last_sequence, updated_at_utc, schema_fingerprint)
            VALUES
                ($project, $table, $lastUpdate, $lastSeq, $updatedAt, $fingerprint)
            ON CONFLICT (project_name, table_name)
            DO UPDATE SET
                last_update_time = excluded.last_update_time,
                last_sequence = excluded.last_sequence,
                updated_at_utc = excluded.updated_at_utc,
                schema_fingerprint = COALESCE(excluded.schema_fingerprint, sync_watermarks.schema_fingerprint)
            """;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("$project", projectName);
        cmd.Parameters.AddWithValue("$table", tableName);
        cmd.Parameters.AddWithValue("$lastUpdate", watermark.LastUpdateTime?.ToString("O") ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$lastSeq", watermark.LastSequence ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$updatedAt", watermark.UpdatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$fingerprint", watermark.SchemaFingerprint ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SaveSyncReportAsync(SyncRunReport report, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO sync_run_history
                (table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message)
            VALUES
                ($table, $mode, $start, $finish, $read, $loaded, $batches, $bytes, $ok, $err)
            """;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("$table", report.TableName);
        cmd.Parameters.AddWithValue("$mode", report.Mode.ToString());
        cmd.Parameters.AddWithValue("$start", report.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$finish", report.FinishedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$read", report.RowsRead);
        cmd.Parameters.AddWithValue("$loaded", report.RowsLoaded);
        cmd.Parameters.AddWithValue("$batches", report.BatchesSent);
        cmd.Parameters.AddWithValue("$bytes", report.BytesSent);
        cmd.Parameters.AddWithValue("$ok", report.Succeeded ? 1 : 0);
        cmd.Parameters.AddWithValue("$err", report.ErrorMessage ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SaveInspectionReportAsync(InspectionReport report, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO inspection_history
                (table_name, from_day, to_day, checked_at_utc, mismatch_count, healed_count, details_json, succeeded, error_message)
            VALUES
                ($table, $fromDay, $toDay, $checkedAt, $mismatches, $healed, $details, $ok, $err)
            """;

        var detailsJson = JsonSerializer.Serialize(new
        {
            report.Mismatches,
            report.HealedPartitions
        });

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("$table", report.TableName);
        cmd.Parameters.AddWithValue("$fromDay", report.FromDay.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$toDay", report.ToDay.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$checkedAt", report.CheckedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$mismatches", report.Mismatches.Count);
        cmd.Parameters.AddWithValue("$healed", report.HealedPartitions.Count);
        cmd.Parameters.AddWithValue("$details", detailsJson);
        cmd.Parameters.AddWithValue("$ok", report.Succeeded ? 1 : 0);
        cmd.Parameters.AddWithValue("$err", report.ErrorMessage ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SaveWideTableReportAsync(WideTableRunReport report, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO wide_table_run_history
                (wide_table_name, action, started_at_utc, finished_at_utc, succeeded, message, error_message)
            VALUES
                ($name, $action, $start, $finish, $ok, $msg, $err)
            """;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("$name", report.WideTableName);
        cmd.Parameters.AddWithValue("$action", report.Action);
        cmd.Parameters.AddWithValue("$start", report.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$finish", report.FinishedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$ok", report.Succeeded ? 1 : 0);
        cmd.Parameters.AddWithValue("$msg", report.Message ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$err", report.ErrorMessage ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WideTableRunReport>> GetRecentWideTableReportsAsync(
        string? wideTableName,
        int limit,
        CancellationToken ct)
    {
        var bounded = Math.Clamp(limit, 1, 500);
        var hasFilter = !string.IsNullOrWhiteSpace(wideTableName);
        var sql = hasFilter
            ? """
              SELECT wide_table_name, action, started_at_utc, finished_at_utc, succeeded, message, error_message
              FROM wide_table_run_history
              WHERE wide_table_name = $name
              ORDER BY id DESC
              LIMIT $limit
              """
            : """
              SELECT wide_table_name, action, started_at_utc, finished_at_utc, succeeded, message, error_message
              FROM wide_table_run_history
              ORDER BY id DESC
              LIMIT $limit
              """;

        var results = new List<WideTableRunReport>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(sql, conn);
        if (hasFilter)
        {
            cmd.Parameters.AddWithValue("$name", wideTableName);
        }

        cmd.Parameters.AddWithValue("$limit", bounded);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new WideTableRunReport(
                WideTableName: reader.GetString(0),
                Action: reader.GetString(1),
                StartedAtUtc: DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                FinishedAtUtc: DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                Succeeded: reader.GetInt32(4) != 0,
                Message: reader.IsDBNull(5) ? null : reader.GetString(5),
                ErrorMessage: reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return results;
    }

    private static async Task EnsureSchemaFingerprintColumnAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var pragma = new SqliteCommand("PRAGMA table_info(sync_watermarks);", conn);
        await using var reader = await pragma.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetString(1).Equals("schema_fingerprint", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await using var alter = new SqliteCommand("ALTER TABLE sync_watermarks ADD COLUMN schema_fingerprint TEXT NULL;", conn);
        await alter.ExecuteNonQueryAsync(ct);
    }

    private sealed class FileLockHandle(FileStream stream) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
