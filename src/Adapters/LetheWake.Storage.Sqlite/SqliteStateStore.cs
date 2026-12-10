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
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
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
