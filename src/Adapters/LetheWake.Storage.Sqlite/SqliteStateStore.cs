using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed partial class SqliteStateStore : IStateStore, IRecoveryStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_writeGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _connectionString;
    private readonly string _lockDirectory;
    private readonly SemaphoreSlim _writeGate;

    public SqliteStateStore(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _lockDirectory = Path.Combine(directory ?? Path.GetTempPath(), ".lethewake.locks");
        _writeGate = s_writeGates.GetOrAdd(fullPath, static _ => new SemaphoreSlim(1, 1));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 60
        }.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct);
            await using var pragma = new SqliteCommand(SqliteSqlWriter.BusyTimeout, conn);
            await pragma.ExecuteNonQueryAsync(ct);
            // The W1 write fence triggers ask this connection-local function for permission. A pre-W1
            // host never registers it, so its INSERT/UPDATE/DELETE on a migrated database fails at the
            // SQLite layer (reads keep working). Only connections opened by this class authorize writes.
            conn.CreateFunction(SqliteSqlWriter.WriteFenceFunction, static () => 1L);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private async Task WithWriteGateAsync(Func<Task> action, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            await action();
        }
        finally
        {
            _writeGate.Release();
        }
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
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
        {
            return ValueTask.FromResult<IAsyncDisposable?>(null);
        }
    }

    public Task InitializeAsync(CancellationToken ct) => WithWriteGateAsync(async () =>
    {
        const string ddl = SqliteSqlWriter.Schema + SqliteSqlWriter.RecoverySchema + VerificationStateSqlWriter.Schema;

        await using var conn = await OpenConnectionAsync(ct);
        using var tx = conn.BeginTransaction(deferred: false);
        await using var cmd = new SqliteCommand(ddl, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);

        await EnsureSchemaFingerprintColumnAsync(conn, tx, ct);
        await EnsureEvidenceSchemaAsync(conn, tx, ct);
        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }, ct);

    public async Task<SyncWatermark?> GetWatermarkAsync(string projectName, string tableName, CancellationToken ct)
    {
        var active = await ReadByNameAsync(projectName, tableName, ct);
        return active ?? await GetLegacyCheckpointAsync(projectName, tableName, ct);
    }

    public async Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct)
    {
        const string sql = SqliteSqlWriter.ReadLegacy;

        await using var conn = await OpenConnectionAsync(ct);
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
        const string sql = SqliteSqlWriter.ReadLegacyList;

        var list = new List<StoredWatermarkEntry>();
        await using var conn = await OpenConnectionAsync(ct);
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

        await reader.DisposeAsync();
        await using var current = new SqliteCommand(SqliteSqlWriter.ActiveCheckpoints, conn);
        current.Parameters.AddWithValue("$project", projectName);
        await using var cursor = await current.ExecuteReaderAsync(ct);
        var merged = list.ToDictionary(x => x.TableName, StringComparer.OrdinalIgnoreCase);
        while (await cursor.ReadAsync(ct))
        {
            var name = cursor.GetString(0);
            merged[name] = new StoredWatermarkEntry(projectName, name, JsonSerializer.Deserialize<SyncWatermark>(cursor.GetString(1))!);
        }
        return merged.Values.ToList();
    }

    public async Task<IReadOnlyList<SyncRunReport>> GetRecentSyncReportsAsync(string? tableName, int limit, CancellationToken ct)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        var sql = string.IsNullOrWhiteSpace(tableName) ? SqliteSqlWriter.SyncHistory : SqliteSqlWriter.SyncHistoryAlternative;

        var list = new List<SyncRunReport>();
        await using var conn = await OpenConnectionAsync(ct);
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
                reader.IsDBNull(9) ? null : reader.GetString(9))
            {
                RowsSkippedByTransform = reader.IsDBNull(10) ? 0 : reader.GetInt64(10),
                RowsEmitted = reader.IsDBNull(11) ? reader.GetInt64(5) : reader.GetInt64(11),
                DecisionDigest = reader.IsDBNull(12) ? null : reader.GetString(12),
                Verification = reader.IsDBNull(13) ? null : Decode<VerificationOutcome>(reader.GetString(13))
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<InspectionReport>> GetRecentInspectionReportsAsync(string? tableName, int limit, CancellationToken ct)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        var sql = string.IsNullOrWhiteSpace(tableName) ? SqliteSqlWriter.InspectionHistory : SqliteSqlWriter.InspectionHistoryAlternative;

        var list = new List<InspectionReport>();
        await using var conn = await OpenConnectionAsync(ct);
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
                reader.IsDBNull(6) ? null : reader.GetString(6),
                details?.Skipped ?? false,
                details?.VerifiedPartitions,
                details?.IsCold ?? false));
        }

        return list;
    }

    private sealed record InspectionDetailsDto(
        List<PartitionDiff>? Mismatches,
        List<DateOnly>? HealedPartitions,
        bool Skipped = false,
        List<DateOnly>? VerifiedPartitions = null,
        bool IsCold = false);

    public Task SaveWatermarkAsync(string projectName, string tableName, SyncWatermark watermark, CancellationToken ct) =>
        WithWriteGateAsync(async () =>
        {
            const string sql = SqliteSqlWriter.WriteLegacy;

            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await using var cmd = new SqliteCommand(sql, conn, tx);
            cmd.Parameters.AddWithValue("$project", projectName);
            cmd.Parameters.AddWithValue("$table", tableName);
            cmd.Parameters.AddWithValue("$lastUpdate", watermark.LastUpdateTime?.ToString("O") ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$lastSeq", watermark.LastSequence ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$updatedAt", watermark.UpdatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$fingerprint", watermark.SchemaFingerprint ?? (object)DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
            tx.Commit();
        }, ct);

    public Task SaveSyncReportAsync(SyncRunReport report, CancellationToken ct) =>
        WithWriteGateAsync(async () =>
        {
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await WriteReportAsync(conn, tx, report, ct);
            tx.Commit();
        }, ct);

    private static async Task WriteReportAsync(SqliteConnection conn, SqliteTransaction? tx, SyncRunReport report, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.WriteReport, conn, tx);
        cmd.Parameters.AddWithValue("$verification", report.Verification == null ? DBNull.Value : JsonSerializer.Serialize(report.Verification));
        cmd.Parameters.AddWithValue("$skipped", report.RowsSkippedByTransform);
        cmd.Parameters.AddWithValue("$emitted", report.RowsEmitted);
        cmd.Parameters.AddWithValue("$decision", (object?)report.DecisionDigest ?? DBNull.Value);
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

    public Task SaveInspectionReportAsync(InspectionReport report, CancellationToken ct) =>
        WithWriteGateAsync(async () =>
        {
            const string sql = SqliteSqlWriter.WriteInspection;

            var detailsJson = JsonSerializer.Serialize(new
            {
                report.Mismatches,
                report.HealedPartitions,
                report.Skipped,
                report.VerifiedPartitions,
                report.IsCold
            });

            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await using var cmd = new SqliteCommand(sql, conn, tx);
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
            tx.Commit();
        }, ct);

    public Task SaveWideTableReportAsync(WideTableRunReport report, CancellationToken ct) =>
        WithWriteGateAsync(async () =>
        {
            const string sql = SqliteSqlWriter.WriteWideReport;

            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await using var cmd = new SqliteCommand(sql, conn, tx);
            cmd.Parameters.AddWithValue("$name", report.WideTableName);
            cmd.Parameters.AddWithValue("$action", report.Action);
            cmd.Parameters.AddWithValue("$start", report.StartedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$finish", report.FinishedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$ok", report.Succeeded ? 1 : 0);
            cmd.Parameters.AddWithValue("$msg", report.Message ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$err", report.ErrorMessage ?? (object)DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
            tx.Commit();
        }, ct);

    public async Task<IReadOnlyList<WideTableRunReport>> GetRecentWideTableReportsAsync(
        string? wideTableName,
        int limit,
        CancellationToken ct)
    {
        var bounded = Math.Clamp(limit, 1, 500);
        var hasFilter = !string.IsNullOrWhiteSpace(wideTableName);
        var sql = hasFilter ? SqliteSqlWriter.WideHistory : SqliteSqlWriter.WideHistoryAlternative;

        var results = new List<WideTableRunReport>();
        await using var conn = await OpenConnectionAsync(ct);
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

    private static async Task EnsureSchemaFingerprintColumnAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using var pragma = new SqliteCommand(SqliteSqlWriter.Columns, conn, tx);
        await using var reader = await pragma.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetString(1).Equals("schema_fingerprint", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        await using var alter = new SqliteCommand(SqliteSqlWriter.AddFingerprint, conn, tx);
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
