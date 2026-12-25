using System.Data;
using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using MySqlConnector;

namespace LetheWake.Sources.MySql;

/// <summary>
/// MySQL source adapter (WMS / OA databases) backed by MySqlConnector.
/// All SQL emission is delegated to MySqlSqlWriter (NameGuard-checked, parameterized).
/// </summary>
public sealed class MySqlSourceAdapter : ISourceAdapter, ISourceBoundary, ITableCatalog<SourceConnectionConfig>, ISourceConnectionBuilder, ISourceConnectionUpdater, ISourceCapabilityProbe
{
    public async Task<IReadOnlyList<string>> ListTablesAsync(SourceConnectionConfig config, string? schema, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(CredentialResolver.ResolveConnectionString(config));
        await connection.OpenAsync(ct);
        await using var command = CreateCommand(connection, MySqlSqlWriter.ListTables(schema), config.CommandTimeoutSeconds);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tables = new List<string>();
        while (tables.Count < 500 && await reader.ReadAsync(ct))
            tables.Add(reader.GetString(0));
        return tables;
    }

    public string BuildConnectionString(string host, int port, string database, string username, string password,
        bool sid, string? tls, string? charset)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = host, Port = (uint)port, Database = database, UserID = username, Password = password
        };
        if (!string.IsNullOrEmpty(tls))
        {
            if (tls is not ("Preferred" or "Required" or "VerifyCA" or "VerifyFull" or "Disabled"))
                throw new ArgumentException("connection_invalid");
            builder.SslMode = Enum.Parse<MySqlSslMode>(tls);
        }
        if (!string.IsNullOrEmpty(charset)) builder.CharacterSet = charset;
        return builder.ConnectionString;
    }

    public string UpdateConnectionString(string existingConnectionString, string? host, int? port, string? database,
        string? username, string? password, bool? sid, string? tls, string? charset)
    {
        var builder = new MySqlConnectionStringBuilder(existingConnectionString);
        if (!string.IsNullOrWhiteSpace(host)) builder.Server = host.Trim();
        if (port is > 0) builder.Port = (uint)port.Value;
        if (!string.IsNullOrWhiteSpace(database)) builder.Database = database.Trim();
        if (!string.IsNullOrWhiteSpace(username)) builder.UserID = username.Trim();
        if (password is not null) builder.Password = password;
        if (!string.IsNullOrEmpty(tls))
        {
            if (tls is not ("Preferred" or "Required" or "VerifyCA" or "VerifyFull" or "Disabled"))
            {
                throw new ArgumentException("connection_invalid");
            }

            builder.SslMode = Enum.Parse<MySqlSslMode>(tls);
        }

        if (!string.IsNullOrEmpty(charset)) builder.CharacterSet = charset;
        return builder.ConnectionString;
    }

    internal static string BuildProbeConnectionString(string connectionString) =>
        new MySqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    public SourceKind Kind => SourceKind.MySql;

    public async Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct)
    {
        var resolved = CredentialResolver.ResolveConnectionString(connection);
        await using var conn = new MySqlConnection(BuildProbeConnectionString(resolved));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, MySqlSqlWriter.WriteProbe(), connection.CommandTimeoutSeconds);
        _ = await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<SyncWatermark> CaptureBoundaryAsync(
        SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
    {
        if (table.IncrementalStrategy != IncrementalStrategy.UpdateTime)
        {
            throw new InvalidOperationException("mysql_incremental_strategy_unsupported");
        }

        await using var conn = new MySqlConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, MySqlSqlWriter.WriteSourceTimeQuery(), connection.CommandTimeoutSeconds);
        var clock = await cmd.ExecuteScalarAsync(ct);
        return clock is DateTime time
            ? new SyncWatermark(new DateTimeOffset(time), null, DateTimeOffset.UtcNow)
            : throw new InvalidOperationException("source_clock_unavailable");
    }

    public async Task<TableSchema> DescribeTableAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        var stmt = MySqlSqlWriter.WriteDescribeColumnsQuery(table.SourceSchema, table.SourceTable);
        var cols = new List<ColumnSchema>();

        await using var conn = new MySqlConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            var nativeType = reader.GetString(1);
            var nullable = !reader.IsDBNull(2) && reader.GetString(2).Equals("YES", StringComparison.OrdinalIgnoreCase);
            int? precision = reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3));
            int? scale = reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4));
            int? maxLen = reader.IsDBNull(5) ? null : (int)Math.Min(Convert.ToInt64(reader.GetValue(5)), int.MaxValue);
            var isPk = !reader.IsDBNull(6) && reader.GetString(6).Equals("PRI", StringComparison.OrdinalIgnoreCase);

            var canonical = MySqlSqlWriter.MapNativeType(nativeType);
            if (nativeType.Equals("bit", StringComparison.OrdinalIgnoreCase) &&
                !reader.GetString(7).Equals("bit(1)", StringComparison.OrdinalIgnoreCase))
            {
                // BIT(n) is an unsigned bit field. DECIMAL(20,0) also covers BIT(64).
                canonical = CanonicalType.Decimal;
                nativeType = "DECIMAL";
                precision = 20;
                scale = 0;
            }
            if (reader.GetString(7).Contains("unsigned", StringComparison.OrdinalIgnoreCase))
            {
                if (nativeType.Equals("bigint", StringComparison.OrdinalIgnoreCase))
                {
                    canonical = CanonicalType.Decimal;
                    precision = 20;
                    scale = 0;
                }
                else if (canonical == CanonicalType.Int32)
                {
                    canonical = CanonicalType.Int64;
                }

                nativeType += " unsigned";
            }

            cols.Add(new ColumnSchema(name, canonical, nativeType, nullable, precision, scale, maxLen, isPk));
        }

        var fingerprint = SchemaFingerprint.Compute(table.SourceSchema, table.SourceTable, cols);
        return new TableSchema(table.SourceSchema, table.SourceTable, cols, fingerprint);
    }

    /// <summary>
    /// Optional 05-C2 capability probe. MySQL has no sequence-ordered Oracle MLOG and no Data Guard
    /// visible-commit boundary, so no safe boundary or source cleanup can be proven here: return
    /// the frozen conservative Unknown facts. Existing UpdateTime / CURRENT_TIMESTAMP(6) metadata,
    /// SQL translation and incremental behaviour are unchanged.
    /// </summary>
    public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct) =>
        Task.FromResult(SourceCapabilityFacts.Unknown with { BlockerCode = "mysql_capability_facts_unavailable" });

    public async Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        var desiredSplits = Math.Max(1, table.Parallelism);
        if (desiredSplits == 1 || table.PrimaryKeys.Count != 1)
        {
            return [new FullScanSplit("full_0")];
        }

        var pkCol = table.PrimaryKeys[0];
        try
        {
            var stmt = MySqlSqlWriter.WritePrimaryKeyBoundsQuery(table, pkCol);
            await using var conn = new MySqlConnection(CredentialResolver.ResolveConnectionString(connection));
            await conn.OpenAsync(ct);
            await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);
            await using var reader = await cmd.ExecuteReaderAsync(ct);

            if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                return [new FullScanSplit("full_0")];
            }

            if (!long.TryParse(reader.GetValue(0).ToString(), out var minId) ||
                !long.TryParse(reader.GetValue(1).ToString(), out var maxId) ||
                maxId <= minId)
            {
                return [new FullScanSplit("full_0")];
            }

            return SourceReadWindow.NumericSplits(pkCol, minId, maxId, desiredSplits);
        }
        catch (MySqlException) when (!ct.IsCancellationRequested)
        {
            return [new FullScanSplit("full_0")];
        }
    }

    public async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var stmt = MySqlSqlWriter.WriteSelect(table, split);
        var settings = new MySqlConnectionStringBuilder(CredentialResolver.ResolveConnectionString(connection));
        if (!settings.ContainsKey("Treat Tiny As Boolean")) settings.TreatTinyAsBoolean = false;
        await using var conn = new MySqlConnection(settings.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        var updateOrdinal = FindColumnIndex(table.Columns, table.UpdateTimeColumn);
        var colCount = table.Columns.Count;
        var decimalColumns = Enumerable.Range(0, colCount)
            .Select(i => reader.GetDataTypeName(i).Equals("DECIMAL", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        while (await reader.ReadAsync(ct))
        {
            var values = new object?[colCount];
            for (var i = 0; i < colCount; i++)
            {
                values[i] = reader.IsDBNull(i) ? null
                    : decimalColumns[i] ? reader.GetMySqlDecimal(i).ToString() : reader.GetValue(i);
            }

            yield return new RowRecord(values, RowOperation.Upsert, ExtractWatermarkTime(values, updateOrdinal));
        }
    }

    public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark? watermark,
        CancellationToken ct)
    {
        if (table.IncrementalStrategy != IncrementalStrategy.UpdateTime)
        {
            throw new InvalidOperationException("mysql_incremental_strategy_unsupported");
        }
        if (string.IsNullOrWhiteSpace(table.UpdateTimeColumn))
        {
            throw new InvalidOperationException(
                $"MySQL table '{table.Name}' requires UpdateTimeColumn for incremental sync.");
        }

        var since = SourceReadWindow.Since(table, watermark);
        var split = new UpdateTimeSinceSplit("inc_updatetime", table.UpdateTimeColumn, since);

        return ReadSplitAsync(connection, table, split, ct);
    }

    public IAsyncEnumerable<RowRecord> ReadPartitionAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            throw new InvalidOperationException($"Table '{table.Name}' requires PartitionColumn for partition reads.");
        }

        var split = new TimeRangeSplit(
            $"p_{partitionDay:yyyyMMdd}",
            table.PartitionColumn,
            partitionDay.ToDateTime(TimeOnly.MinValue),
            partitionDay.AddDays(1).ToDateTime(TimeOnly.MinValue));

        return ReadSplitAsync(connection, table, split, ct);
    }

    public async Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken ct)
    {
        var stmt = MySqlSqlWriter.WritePartitionFingerprintsQuery(table, fromDay, toDay);
        var results = new List<PartitionFingerprint>();

        await using var conn = new MySqlConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var day = DateOnly.FromDateTime(reader.GetDateTime(0));
            var count = reader.GetInt64(1);
            decimal? checksum = reader.IsDBNull(2) ? null : ExactDecimal.Parse(reader.GetMySqlDecimal(2).ToString());
            long? hashSum = reader.IsDBNull(3) ? null : reader.GetInt64(3);
            results.Add(new PartitionFingerprint(day, count, checksum, hashSum));
        }

        return results;
    }

    public Task AcknowledgeWatermarkAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark watermark,
        CancellationToken ct) => Task.CompletedTask;

    private static MySqlCommand CreateCommand(MySqlConnection conn, SqlStatement stmt, int timeoutSeconds)
    {
        var cmd = new MySqlCommand(stmt.Sql, conn) { CommandTimeout = timeoutSeconds };
        foreach (var param in stmt.Parameters)
        {
            cmd.Parameters.AddWithValue(param.Name, param.Value ?? DBNull.Value);
        }

        return cmd;
    }

    private static int FindColumnIndex(List<string> columns, string? columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return -1;
        }

        return columns.FindIndex(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase));
    }

    private static DateTimeOffset? ExtractWatermarkTime(object?[] values, int ordinal)
    {
        if (ordinal < 0 || ordinal >= values.Length || values[ordinal] is null)
        {
            return null;
        }

        return values[ordinal] switch
        {
            DateTime dt => new DateTimeOffset(dt),
            DateTimeOffset dto => dto,
            _ => null
        };
    }
}
