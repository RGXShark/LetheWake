using System.Data;
using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Oracle.ManagedDataAccess.Client;

namespace LetheWake.Sources.Oracle;

/// <summary>
/// Pure-managed Oracle source adapter backed by Oracle.ManagedDataAccess.Core (no JVM, no Instant Client).
/// All SQL emission is delegated to OracleSqlWriter (NameGuard-checked, bind-parameterized).
/// </summary>
public sealed class OracleSourceAdapter : ISourceAdapter
{
    public SourceKind Kind => SourceKind.Oracle;

    public async Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct)
    {
        await using var conn = new OracleConnection(connection.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new OracleCommand("SELECT 1 FROM DUAL", conn);
        _ = await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<TableSchema> DescribeTableAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        await using var conn = new OracleConnection(connection.ConnectionString);
        await conn.OpenAsync(ct);

        var pkSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pkStmt = OracleSqlWriter.WritePrimaryKeysQuery(table.SourceSchema, table.SourceTable);
        await using (var pkCmd = CreateCommand(conn, pkStmt, connection.CommandTimeoutSeconds))
        await using (var pkReader = await pkCmd.ExecuteReaderAsync(ct))
        {
            while (await pkReader.ReadAsync(ct))
            {
                pkSet.Add(pkReader.GetString(0));
            }
        }

        var cols = new List<ColumnSchema>();
        var colStmt = OracleSqlWriter.WriteDescribeColumnsQuery(table.SourceSchema, table.SourceTable);
        await using (var colCmd = CreateCommand(conn, colStmt, connection.CommandTimeoutSeconds))
        await using (var reader = await colCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var name = reader.GetString(0);
                var nativeType = reader.GetString(1);
                var nullable = !reader.IsDBNull(2) && reader.GetString(2).Equals("Y", StringComparison.OrdinalIgnoreCase);
                int? precision = reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3));
                int? scale = reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4));
                int? maxLen = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5));

                var canonical = OracleSqlWriter.MapNativeType(nativeType, precision, scale);
                cols.Add(new ColumnSchema(
                    name,
                    canonical,
                    nativeType,
                    nullable,
                    precision,
                    scale,
                    maxLen,
                    pkSet.Contains(name)));
            }
        }

        var fingerprint = SchemaFingerprint.Compute(table.SourceSchema, table.SourceTable, cols);
        return new TableSchema(table.SourceSchema, table.SourceTable, cols, fingerprint);
    }

    public async Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        var desiredSplits = Math.Max(1, table.Parallelism);
        if (desiredSplits == 1)
        {
            return [new FullScanSplit("full_0")];
        }

        // Physical ROWID extent splitting (uses user_extents or dba_extents when cross-schema).
        // Falls back cleanly to a single full scan if extent dictionary views are not granted.
        try
        {
            var stmt = OracleSqlWriter.WriteExtentRangesQuery(table.SourceSchema, table.SourceTable, desiredSplits);
            await using var conn = new OracleConnection(connection.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

            var ranges = new List<(string Start, string End)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ranges.Add((reader.GetString(0), reader.GetString(1)));
            }

            if (ranges.Count == 0)
            {
                return [new FullScanSplit("full_0")];
            }

            var chunkSize = (int)Math.Ceiling(ranges.Count / (double)desiredSplits);
            var splits = new List<SplitSpec>(desiredSplits);
            for (var i = 0; i < ranges.Count; i += chunkSize)
            {
                var startRid = ranges[i].Start;
                var endRid = ranges[Math.Min(i + chunkSize - 1, ranges.Count - 1)].End;
                splits.Add(new OracleRowIdRangeSplit($"rowid_{splits.Count:D3}", startRid, endRid));
            }

            return splits;
        }
        catch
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
        var stmt = OracleSqlWriter.WriteSelect(table, split);

        await using var conn = new OracleConnection(connection.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        reader.FetchSize = Math.Max(reader.RowSize * 1024, connection.FetchSizeBytes);

        var updateOrdinal = FindColumnIndex(table.Columns, table.UpdateTimeColumn);
        var columnCount = table.Columns.Count;
        var isMlog = split is OracleMlogSinceSplit;

        while (await reader.ReadAsync(ct))
        {
            var values = new object?[columnCount];
            for (var i = 0; i < columnCount; i++)
            {
                values[i] = ReadOracleValueSafe(reader, i);
            }

            var wmTime = ExtractWatermarkTime(values, updateOrdinal);
            if (isMlog)
            {
                var dmlType = reader.IsDBNull(columnCount) ? "U" : reader.GetString(columnCount);
                var seq = reader.GetInt64(columnCount + 1);
                var op = dmlType.Equals("D", StringComparison.OrdinalIgnoreCase)
                    ? RowOperation.Delete
                    : RowOperation.Upsert;
                yield return new RowRecord(values, op, wmTime, seq);
            }
            else
            {
                yield return new RowRecord(values, RowOperation.Upsert, wmTime);
            }
        }
    }

    public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark? watermark,
        CancellationToken ct)
    {
        SplitSpec split;
        if (table.IncrementalStrategy == IncrementalStrategy.OracleMlog)
        {
            if (string.IsNullOrWhiteSpace(table.OracleMlogTable))
            {
                throw new InvalidOperationException(
                    $"Table '{table.Name}' uses OracleMlog strategy but OracleMlogTable is not configured.");
            }

            split = new OracleMlogSinceSplit(
                "inc_mlog",
                table.OracleMlogTable,
                table.PrimaryKeys,
                watermark?.LastSequence ?? 0L);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(table.UpdateTimeColumn))
            {
                throw new InvalidOperationException(
                    $"Table '{table.Name}' uses UpdateTime strategy but UpdateTimeColumn is not configured.");
            }

            var since = watermark?.LastUpdateTime?.LocalDateTime.AddSeconds(-Math.Max(0, table.LookbackSeconds))
                ?? DateTime.Now.AddDays(-1);
            split = new UpdateTimeSinceSplit("inc_updatetime", table.UpdateTimeColumn, since);
        }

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
        var stmt = OracleSqlWriter.WritePartitionFingerprintsQuery(table, fromDay, toDay);
        var results = new List<PartitionFingerprint>();

        await using var conn = new OracleConnection(connection.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var day = DateOnly.FromDateTime(reader.GetDateTime(0));
            var count = reader.GetInt64(1);
            decimal? checksum = reader.IsDBNull(2) ? null : Convert.ToDecimal(reader.GetValue(2));
            results.Add(new PartitionFingerprint(day, count, checksum));
        }

        return results;
    }

    public async Task AcknowledgeWatermarkAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark watermark,
        CancellationToken ct)
    {
        if (table.IncrementalStrategy != IncrementalStrategy.OracleMlog ||
            !table.PurgeOracleMlogAfterSync ||
            string.IsNullOrWhiteSpace(table.OracleMlogTable) ||
            !watermark.LastSequence.HasValue)
        {
            return;
        }

        var stmt = OracleSqlWriter.WritePurgeMlogStatement(
            table.SourceSchema, table.OracleMlogTable, watermark.LastSequence.Value);

        await using var conn = new OracleConnection(connection.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static OracleCommand CreateCommand(OracleConnection conn, SqlStatement stmt, int timeoutSeconds)
    {
        var cmd = new OracleCommand(stmt.Sql, conn)
        {
            BindByName = true,
            CommandTimeout = timeoutSeconds
        };

        foreach (var param in stmt.Parameters)
        {
            cmd.Parameters.Add(param.Name, param.Value ?? DBNull.Value);
        }

        return cmd;
    }

    private static object? ReadOracleValueSafe(OracleDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        try
        {
            return reader.GetValue(ordinal);
        }
        catch (OverflowException)
        {
            // Oracle NUMBER(38) exceeds C# decimal's 28-29 digit limit; preserve exact precision as string.
            return reader.GetOracleDecimal(ordinal).ToString();
        }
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
