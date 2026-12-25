using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace LetheWake.Sources.Oracle;

/// <summary>
/// Pure-managed Oracle source adapter backed by Oracle.ManagedDataAccess.Core (no JVM, no Instant Client).
/// Supports multi-tier parallel splitting (ROWID extents -> PartitionColumn time ranges -> numeric PK ranges -> full scan),
/// UPDATE_TIME / MLOG$_ incremental modes, 38-digit NUMBER overflow protection, and cross-DB MD5 partition fingerprints.
/// </summary>
public sealed class OracleSourceAdapter : ISourceAdapter, ISourceBoundary, ITableCatalog<SourceConnectionConfig>, ISourceConnectionBuilder, ISourceConnectionUpdater, ISourceCapabilityProbe
{
    public async Task<IReadOnlyList<string>> ListTablesAsync(SourceConnectionConfig config, string? schema, CancellationToken ct)
    {
        await using var connection = new OracleConnection(CredentialResolver.ResolveConnectionString(config));
        await connection.OpenAsync(ct);
        await using var command = CreateCommand(connection, OracleSqlWriter.ListTables(schema), config.CommandTimeoutSeconds);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tables = new List<string>();
        while (tables.Count < 500 && await reader.ReadAsync(ct))
            tables.Add(reader.GetString(0));
        return tables;
    }

    public string BuildConnectionString(string host, int port, string database, string username, string password,
        bool sid, string? tls, string? charset)
    {
        var address = sid
            ? $"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST={host})(PORT={port}))(CONNECT_DATA=(SID={database})))"
            : $"{host}:{port}/{database}";
        return new OracleConnectionStringBuilder { DataSource = address, UserID = username, Password = password }.ConnectionString;
    }

    public string UpdateConnectionString(string existingConnectionString, string? host, int? port, string? database,
        string? username, string? password, bool? sid, string? tls, string? charset)
    {
        var builder = ParseBuilder(existingConnectionString);
        if (!string.IsNullOrWhiteSpace(username)) builder.UserID = username.Trim();
        if (password is not null) builder.Password = password;
        bool addressRequested = !string.IsNullOrWhiteSpace(host) || port is > 0 ||
            !string.IsNullOrWhiteSpace(database) || sid.HasValue;
        if (!addressRequested)
        {
            return builder.ConnectionString;
        }

        var dataSource = (builder.DataSource ?? "").Trim();
        if (TryParseStandardDescriptor(dataSource, out var standard))
        {
            string newHost = string.IsNullOrWhiteSpace(host) ? standard.Host : host.Trim();
            int newPort = port is > 0 ? port.Value : standard.Port;
            string newDatabase = string.IsNullOrWhiteSpace(database) ? standard.Database : database.Trim();
            bool newSid = sid ?? standard.Sid;
            if (string.Equals(newHost, standard.Host, StringComparison.OrdinalIgnoreCase) &&
                newPort == standard.Port &&
                string.Equals(newDatabase, standard.Database, StringComparison.Ordinal) &&
                newSid == standard.Sid)
            {
                return builder.ConnectionString;
            }

            builder.DataSource = BuildDescriptor(standard.Protocol, newHost, newPort, newDatabase, newSid);
            return builder.ConnectionString;
        }

        if (TryParseEasyConnect(dataSource, out var easy))
        {
            string newHost = string.IsNullOrWhiteSpace(host) ? easy.Host : host.Trim();
            int newPort = port is > 0 ? port.Value : easy.Port;
            bool newSid = sid ?? easy.Sid;
            string? newDatabase = string.IsNullOrWhiteSpace(database) ? easy.Database : database.Trim();
            if (string.Equals(newHost, easy.Host, StringComparison.OrdinalIgnoreCase) &&
                newPort == easy.Port &&
                string.Equals(newDatabase, easy.Database, StringComparison.Ordinal) &&
                newSid == easy.Sid)
            {
                return builder.ConnectionString;
            }

            builder.DataSource = newSid
                ? BuildDescriptor("TCP", newHost, newPort, newDatabase ?? "", true)
                : $"{easy.Prefix}{newHost}:{newPort}" + (string.IsNullOrEmpty(newDatabase) ? "" : $"/{newDatabase}");
            return builder.ConnectionString;
        }

        if (TryParseTns(dataSource, out var root))
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ports = new HashSet<int>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasSid = false;
            bool hasService = false;
            CollectTns(root, hosts, ports, names, ref hasSid, ref hasService);
            bool matches = true;
            if (!string.IsNullOrWhiteSpace(host) && !hosts.Contains(host.Trim())) matches = false;
            if (port is > 0 && !ports.Contains(port.Value)) matches = false;
            if (!string.IsNullOrWhiteSpace(database) && !names.Contains(database.Trim())) matches = false;
            if (sid is { } requestedSid)
            {
                bool existingSid = hasSid && !hasService;
                if ((hasSid || hasService) && requestedSid != existingSid) matches = false;
            }

            if (!matches)
            {
                throw new InvalidOperationException("connection_descriptor_unsupported");
            }

            return builder.ConnectionString;
        }

        throw new InvalidOperationException("connection_descriptor_unsupported");
    }

    internal static string BuildProbeConnectionString(string connectionString) =>
        new OracleConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    public SourceKind Kind => SourceKind.Oracle;

    public async Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct)
    {
        var resolved = CredentialResolver.ResolveConnectionString(connection);
        await using var conn = new OracleConnection(BuildProbeConnectionString(resolved));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, OracleSqlWriter.WriteProbe(), connection.CommandTimeoutSeconds);
        _ = await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<SyncWatermark> CaptureBoundaryAsync(
        SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
    {
        if (table.IncrementalStrategy == IncrementalStrategy.OracleMlog)
        {
            // MAX(SEQUENCE$$) can skip transactions that have not yet committed.
            throw new InvalidOperationException("mlog_explicit_sequence_required");
        }

        await using var conn = new OracleConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);

        // A lag sample does not bind business timestamps to replayed commits.
        var query = new OracleConnectionCapabilityQuery(conn, connection.CommandTimeoutSeconds);
        var role = await OracleSourceCapabilityProbe.ProbeRoleAsync(query, ct);
        if (role.IsPhysicalStandby)
            throw new InvalidOperationException("source_boundary_unavailable");
        var clock = await ReadSourceClockAsync(query, ct);
        var boundary = SourceReadWindow.ResolveUpperBound(role, clock);
        if (!boundary.IsVerified)
        {
            throw new InvalidOperationException($"source_visibility_unverified:{boundary.ReasonCode}");
        }

        return new SyncWatermark(new DateTimeOffset(boundary.SafeUpperExclusive!.Value), null, DateTimeOffset.UtcNow);
    }

    private static async Task<DateTime> ReadSourceClockAsync(IOracleCapabilityQuery query, CancellationToken ct)
    {
        var result = await query.QueryAsync(OracleSqlWriter.WriteSourceTimeQuery(), ct);
        if (!result.Succeeded || result.Rows.Count == 0 || result.Rows[0].Length == 0 ||
            result.Rows[0][0] is not DateTime time)
        {
            throw new InvalidOperationException("source_clock_unavailable");
        }

        return time;
    }

    public async Task<TableSchema> DescribeTableAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        await using var conn = new OracleConnection(CredentialResolver.ResolveConnectionString(connection));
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

        var rawColumns = new List<OracleCatalogColumn>();
        var colStmt = OracleSqlWriter.WriteDescribeColumnsQuery(table.SourceSchema, table.SourceTable);
        await using (var colCmd = CreateCommand(conn, colStmt, connection.CommandTimeoutSeconds))
        await using (var reader = await colCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                // Keep the dictionary values verbatim: data_precision null is NOT 0 and data_scale
                // may be negative. Nullability is decided by Oracle's own 'Y'/'N' text.
                var row = new object?[6];
                for (var ordinal = 0; ordinal < row.Length; ordinal++)
                {
                    row[ordinal] = reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
                }

                rawColumns.Add(OracleCatalogColumn.FromRow(row));
            }
        }

        return OracleCatalogMetadata.BuildTableSchema(
            table.SourceSchema, table.SourceTable, rawColumns, (IReadOnlySet<string>)pkSet);
    }

    /// <summary>
    /// Optional 05-C2 capability probe (frozen 01-I contract): returns read-only source facts
    /// (database role, apply lag / visible boundary, MLOG sequence facts). It never performs a
    /// write and never decides a watermark.
    /// </summary>
    public async Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        await using var conn = new OracleConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);
        var query = new OracleConnectionCapabilityQuery(conn, connection.CommandTimeoutSeconds);
        return await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(query, table, ct);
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

        var connStr = CredentialResolver.ResolveConnectionString(connection);

        // Tier 1: Physical ROWID extent splitting (zero index overhead, requires user_extents or dba_extents).
        var rowIdSplits = await TryPlanRowIdSplitsAsync(connStr, connection.CommandTimeoutSeconds, table, desiredSplits, ct);
        if (rowIdSplits is { Count: > 0 })
        {
            return rowIdSplits;
        }

        // Tier 2: PartitionColumn time-range splitting (works for least-privilege read-only MES accounts).
        if (!string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            var timeSplits = await TryPlanTimeRangeSplitsAsync(
                connStr, connection.CommandTimeoutSeconds, table, table.PartitionColumn, desiredSplits, ct);
            if (timeSplits is { Count: > 0 })
            {
                return timeSplits;
            }
        }

        // Tier 3: Single numeric primary-key range splitting.
        if (table.PrimaryKeys.Count == 1)
        {
            var pkSplits = await TryPlanNumericPkSplitsAsync(
                connStr, connection.CommandTimeoutSeconds, table, table.PrimaryKeys[0], desiredSplits, ct);
            if (pkSplits is { Count: > 0 })
            {
                return pkSplits;
            }
        }

        return [new FullScanSplit("full_0")];
    }

    public async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var stmt = OracleSqlWriter.WriteSelect(table, split);

        await using var conn = new OracleConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

        var isMlog = split is OracleMlogSinceSplit;
        var validate = isMlog ? TargetKey.CreateValidator(table) : null;
        await using var reader = await ExecuteReaderAsync(cmd, isMlog, ct);
        reader.FetchSize = Math.Max(reader.RowSize * 1024, connection.FetchSizeBytes);

        var updateOrdinal = FindColumnIndex(table.Columns, table.UpdateTimeColumn);
        var columnCount = table.Columns.Count;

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
                var dmlType = reader.IsDBNull(columnCount) ? "" : reader.GetString(columnCount);
                if (dmlType == "G")
                {
                    throw new InvalidOperationException("mlog_sequence_gap");
                }

                var seq = reader.GetInt64(columnCount + 1);
                var operation = dmlType switch
                {
                    "D" => RowOperation.Delete,
                    "U" => RowOperation.Upsert,
                    _ => throw new InvalidOperationException("mlog_operation_unknown")
                };
                var change = new RowRecord(values, operation, wmTime, seq);
                validate!(change);
                yield return change;
            }
            else
            {
                yield return new RowRecord(values, RowOperation.Upsert, wmTime);
            }
        }
    }

    private static async Task<OracleDataReader> ExecuteReaderAsync(OracleCommand command, bool isMlog, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        }
        catch (OracleException ex) when (isMlog && ex.Number == 904)
        {
            // ORA-00904 carries the specific invalid identifier. Only an identifier naming
            // SEQUENCE$$ is a missing sequence column; any other name is reported as itself.
            throw new InvalidOperationException(OracleErrorClassifier.ClassifyMlogInvalidIdentifier(ex.Message), ex);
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

            if (table.PurgeOracleMlogAfterSync && !table.DedicatedOracleMlog)
            {
                throw new InvalidOperationException("mlog_exclusive_ownership_required");
            }

            split = new OracleMlogSinceSplit(
                "inc_mlog",
                table.OracleMlogTable,
                table.PrimaryKeys,
                watermark?.LastSequence ?? throw new InvalidOperationException("initialization_required"),
                table.MlogMaxBatchRows);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(table.UpdateTimeColumn))
            {
                throw new InvalidOperationException(
                    $"Table '{table.Name}' uses UpdateTime strategy but UpdateTimeColumn is not configured.");
            }

            var since = SourceReadWindow.Since(table, watermark);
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

        await using var conn = new OracleConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var day = DateOnly.FromDateTime(reader.GetDateTime(0));
            var count = reader.GetInt64(1);
            decimal? checksum = reader.IsDBNull(2) ? null : ExactDecimal.Parse(reader.GetString(2));
            long? hashSum = reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3));
            results.Add(new PartitionFingerprint(day, count, checksum, hashSum));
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

        if (!table.DedicatedOracleMlog || watermark.AcknowledgeAfterSequence is not { } after)
        {
            throw new InvalidOperationException("mlog_verified_ack_required");
        }

        if (watermark.LastSequence.Value == after)
        {
            return;
        }

        await using var conn = new OracleConnection(CredentialResolver.ResolveConnectionString(connection));
        await conn.OpenAsync(ct);

        // Source-side purge gate: only a dedicated, sequence-enabled MLOG on a verified writable
        // primary may be cleaned. Missing SEQUENCE$$, a shared log, an unknown role or a read-only
        // standby all block the destructive DELETE (fail-closed, before any DML is sent).
        var capabilityQuery = new OracleConnectionCapabilityQuery(conn, connection.CommandTimeoutSeconds);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            capabilityQuery, table.SourceSchema, table.SourceTable, table.OracleMlogTable, ct);
        var purge = SourceCapabilityPolicy.EvaluateOracleMlogPurge(capability, table.DedicatedOracleMlog);
        if (!purge.Allowed)
        {
            throw new InvalidOperationException($"mlog_purge_blocked:{purge.ReasonCode}");
        }

        var stmt = OracleSqlWriter.WritePurgeMlogStatement(
            table.SourceSchema, table.OracleMlogTable, after, watermark.LastSequence.Value);

        await using var tx = conn.BeginTransaction();
        await using var cmd = CreateCommand(conn, stmt, connection.CommandTimeoutSeconds);
        cmd.Transaction = tx;
        var deleted = await cmd.ExecuteNonQueryAsync(ct);
        if (deleted != 0 && deleted != watermark.LastSequence.Value - after)
        {
            throw new InvalidOperationException("mlog_ack_count_mismatch");
        }

        await tx.CommitAsync(ct);
    }

    private static async Task<IReadOnlyList<SplitSpec>?> TryPlanRowIdSplitsAsync(
        string connStr,
        int timeoutSeconds,
        TableSyncConfig table,
        int desiredSplits,
        CancellationToken ct)
    {
        try
        {
            var stmt = OracleSqlWriter.WriteExtentRangesQuery(table.SourceSchema, table.SourceTable, desiredSplits);
            await using var conn = new OracleConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = CreateCommand(conn, stmt, timeoutSeconds);

            var ranges = new List<(string Start, string End)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ranges.Add((reader.GetString(0), reader.GetString(1)));
            }

            if (ranges.Count == 0)
            {
                return null;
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
        catch (OracleException ex) when (!ct.IsCancellationRequested && ex.Number is 942 or 1031 or 904 or 6550)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<SplitSpec>?> TryPlanTimeRangeSplitsAsync(
        string connStr,
        int timeoutSeconds,
        TableSyncConfig table,
        string timeColumn,
        int desiredSplits,
        CancellationToken ct)
    {
        try
        {
            var stmt = OracleSqlWriter.WriteTimeBoundsQuery(table, timeColumn);
            await using var conn = new OracleConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = CreateCommand(conn, stmt, timeoutSeconds);
            await using var reader = await cmd.ExecuteReaderAsync(ct);

            if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) || reader.IsDBNull(1) || reader.GetInt64(2) != 0)
            {
                return null;
            }

            var minTs = reader.GetDateTime(0);
            var maxTs = reader.GetDateTime(1);
            if (maxTs <= minTs)
            {
                return null;
            }

            // Add 1 second to make upper bound exclusive cover maxTs cleanly.
            var endBound = maxTs.AddSeconds(1);
            var totalTicks = endBound.Ticks - minTs.Ticks;
            var stepTicks = Math.Max(TimeSpan.TicksPerSecond, (totalTicks + desiredSplits - 1) / desiredSplits);
            var splits = new List<SplitSpec>(desiredSplits);

            for (var cursor = minTs; cursor < endBound; )
            {
                var next = cursor.AddTicks(stepTicks);
                if (next > endBound)
                {
                    next = endBound;
                }

                splits.Add(new TimeRangeSplit($"time_{splits.Count:D3}", timeColumn, cursor, next));
                cursor = next;
            }

            return splits;
        }
        catch (OracleException ex) when (!ct.IsCancellationRequested && ex.Number is 942 or 1031)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<SplitSpec>?> TryPlanNumericPkSplitsAsync(
        string connStr,
        int timeoutSeconds,
        TableSyncConfig table,
        string pkColumn,
        int desiredSplits,
        CancellationToken ct)
    {
        try
        {
            var stmt = OracleSqlWriter.WritePrimaryKeyBoundsQuery(table, pkColumn);
            await using var conn = new OracleConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = CreateCommand(conn, stmt, timeoutSeconds);
            await using var reader = await cmd.ExecuteReaderAsync(ct);

            if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                return null;
            }

            if (!long.TryParse(reader.GetValue(0).ToString(), out var minId) ||
                !long.TryParse(reader.GetValue(1).ToString(), out var maxId) ||
                maxId <= minId)
            {
                return null;
            }

            return SourceReadWindow.NumericSplits(pkColumn, minId, maxId, desiredSplits);
        }
        catch (OracleException ex) when (!ct.IsCancellationRequested && ex.Number is 942 or 1031)
        {
            return null;
        }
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

        var fieldType = reader.GetFieldType(ordinal);
        if (fieldType == typeof(decimal) || fieldType == typeof(OracleDecimal))
        {
            // NUMBER: read OracleDecimal so a 38-digit value never passes through double/float.
            // Exact System.Decimal when it fits; otherwise the invariant OracleDecimal text.
            return OracleNumericValues.Normalize(reader.GetOracleDecimal(ordinal));
        }

        try
        {
            return reader.GetValue(ordinal);
        }
        catch (OverflowException)
        {
            // Oracle NUMBER(38) exceeds C# decimal's 28-29 digit limit; preserve exact precision as string.
            return OracleNumericValues.Normalize(reader.GetOracleDecimal(ordinal));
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

    private sealed record TnsNode(string Name, string? Value, List<TnsNode> Children);
    private sealed record StandardDescriptor(string Protocol, string Host, int Port, string Database, bool Sid);
    private sealed record EasyConnectInfo(string Prefix, string Host, int Port, string? Database, bool Sid);

    private static OracleConnectionStringBuilder ParseBuilder(string existing)
    {
        try
        {
            return new OracleConnectionStringBuilder(existing);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
            or DbException or NotSupportedException || ex.GetType().Name == "OracleException")
        {
            return ParseLooseBuilder(existing);
        }
    }

    private static OracleConnectionStringBuilder ParseLooseBuilder(string raw)
    {
        var builder = new OracleConnectionStringBuilder();
        foreach (var (key, value) in ParseLoosePairs(raw))
        {
            switch (key.Trim().ToUpperInvariant())
            {
                case "DATA SOURCE":
                case "DATASOURCE":
                case "SERVER":
                case "HOST":
                case "ADDRESS":
                case "ADDR":
                case "NETWORK ADDRESS":
                    builder.DataSource = value;
                    break;
                case "USER ID":
                case "USERID":
                case "USER":
                case "USERNAME":
                case "UID":
                    builder.UserID = value;
                    break;
                case "PASSWORD":
                case "PWD":
                    builder.Password = value;
                    break;
                default:
                    TrySetOracleOption(builder, key.Trim(), value);
                    break;
            }
        }

        return builder;
    }

    private static void TrySetOracleOption(OracleConnectionStringBuilder builder, string key, string value)
    {
        try
        {
            var normalized = key.ToUpperInvariant();
            if (normalized == "POOLING")
            {
                if (bool.TryParse(value.Trim(), out var pooling)) builder.Pooling = pooling;
                return;
            }

            if (normalized is "CONNECTION TIMEOUT" or "CONNECTIONTIMEOUT")
            {
                if (int.TryParse(value.Trim(), out var timeout)) builder.ConnectionTimeout = timeout;
                return;
            }

            builder[key] = value;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
            or NotSupportedException or OverflowException)
        {
        }
    }

    private static List<(string Key, string Value)> ParseLoosePairs(string raw)
    {
        var pairs = new List<(string Key, string Value)>();
        string? lastKey = null;
        int i = 0;
        while (i < raw.Length)
        {
            int start = i;
            int eq = -1;
            int semi = -1;
            for (int k = i; k < raw.Length; k++)
            {
                if (raw[k] == '=')
                {
                    eq = k;
                    break;
                }

                if (raw[k] == ';')
                {
                    semi = k;
                    break;
                }
            }

            if (semi >= 0 || eq < 0)
            {
                string segment = semi >= 0 ? raw[start..semi] : raw[start..];
                i = semi >= 0 ? semi + 1 : raw.Length;
                if (lastKey is not null)
                {
                    int index = pairs.FindIndex(pair => string.Equals(pair.Key, lastKey, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                    {
                        pairs[index] = (pairs[index].Key, pairs[index].Value + ";" + segment);
                    }
                }

                continue;
            }

            string key = raw[start..eq].Trim();
            i = eq + 1;
            if (key.Length == 0)
            {
                continue;
            }

            while (i < raw.Length && char.IsWhiteSpace(raw[i])) i++;
            string value;
            if (i < raw.Length && (raw[i] == '"' || raw[i] == '\''))
            {
                char quote = raw[i++];
                var valueBuilder = new StringBuilder();
                while (i < raw.Length)
                {
                    char c = raw[i++];
                    if (c == quote)
                    {
                        if (i < raw.Length && raw[i] == quote)
                        {
                            valueBuilder.Append(quote);
                            i++;
                            continue;
                        }

                        break;
                    }

                    valueBuilder.Append(c);
                }

                int close = raw.IndexOf(';', i);
                i = close < 0 ? raw.Length : close + 1;
                value = valueBuilder.ToString();
            }
            else
            {
                int end = raw.IndexOf(';', i);
                if (end < 0) end = raw.Length;
                value = raw[i..end].Trim();
                i = end < raw.Length ? end + 1 : end;
            }

            pairs.Add((key, value));
            lastKey = key;
        }

        return pairs;
    }

    private static bool TryParseTns(string text, out TnsNode root)
    {
        root = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim().Trim('"', '\'');
        if (trimmed.Length == 0 || trimmed[0] != '(')
        {
            return false;
        }

        int index = 0;
        if (!TryParseTnsNode(trimmed, ref index, out var node))
        {
            return false;
        }

        SkipWhitespace(trimmed, ref index);
        if (index != trimmed.Length)
        {
            return false;
        }

        root = node;
        return true;
    }

    private static bool TryParseTnsNode(string text, ref int index, out TnsNode node)
    {
        node = null!;
        SkipWhitespace(text, ref index);
        if (index >= text.Length || text[index] != '(')
        {
            return false;
        }

        index++;
        SkipWhitespace(text, ref index);
        int nameStart = index;
        while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
        {
            index++;
        }

        if (index == nameStart)
        {
            return false;
        }

        string name = text[nameStart..index];
        SkipWhitespace(text, ref index);
        var children = new List<TnsNode>();
        if (index < text.Length && text[index] == '=')
        {
            index++;
            SkipWhitespace(text, ref index);
            if (index < text.Length && text[index] == '(')
            {
                while (true)
                {
                    SkipWhitespace(text, ref index);
                    if (index >= text.Length)
                    {
                        return false;
                    }

                    if (text[index] == ')')
                    {
                        index++;
                        break;
                    }

                    if (text[index] != '(' || !TryParseTnsNode(text, ref index, out var nested))
                    {
                        return false;
                    }

                    children.Add(nested);
                }

                node = new TnsNode(name, null, children);
                return true;
            }

            int valueStart = index;
            while (index < text.Length && text[index] != ')')
            {
                index++;
            }

            if (index >= text.Length)
            {
                return false;
            }

            string value = text[valueStart..index].Trim().Trim('"', '\'');
            index++;
            node = new TnsNode(name, value, children);
            return true;
        }

        while (true)
        {
            SkipWhitespace(text, ref index);
            if (index >= text.Length)
            {
                return false;
            }

            if (text[index] == ')')
            {
                index++;
                break;
            }

            if (text[index] != '(' || !TryParseTnsNode(text, ref index, out var child))
            {
                return false;
            }

            children.Add(child);
        }

        node = new TnsNode(name, null, children);
        return true;
    }

    private static void SkipWhitespace(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }
    }

    private static bool TryParseStandardDescriptor(string dataSource, out StandardDescriptor descriptor)
    {
        descriptor = null!;
        if (!TryParseTns(dataSource, out var root) ||
            !root.Name.Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase) ||
            root.Value is not null || root.Children.Count != 2)
        {
            return false;
        }

        var addressNodes = root.Children.Where(c => c.Name.Equals("ADDRESS", StringComparison.OrdinalIgnoreCase)).ToList();
        var connectNodes = root.Children.Where(c => c.Name.Equals("CONNECT_DATA", StringComparison.OrdinalIgnoreCase)).ToList();
        if (addressNodes.Count != 1 || connectNodes.Count != 1)
        {
            return false;
        }

        var address = addressNodes[0];
        if (address.Value is not null || address.Children.Count == 0)
        {
            return false;
        }

        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in address.Children)
        {
            if (attribute.Value is null || attribute.Children.Count != 0 ||
                !(attribute.Name.Equals("PROTOCOL", StringComparison.OrdinalIgnoreCase) ||
                  attribute.Name.Equals("HOST", StringComparison.OrdinalIgnoreCase) ||
                  attribute.Name.Equals("PORT", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var attributeName = attribute.Name.ToUpperInvariant();
            if (attributeName is not ("PROTOCOL" or "HOST" or "PORT") ||
                !attributes.TryAdd(attributeName, attribute.Value.Trim()))
            {
                return false;
            }
        }

        if (!attributes.TryGetValue("HOST", out var host) || string.IsNullOrWhiteSpace(host) ||
            !attributes.TryGetValue("PORT", out var portText) ||
            !int.TryParse(portText, out int port) || port is < 1 or > 65535)
        {
            return false;
        }

        string protocol = attributes.TryGetValue("PROTOCOL", out var protocolText)
            ? protocolText.ToUpperInvariant() : "TCP";
        if (protocol is not ("TCP" or "TCPS"))
        {
            return false;
        }

        var connect = connectNodes[0];
        if (connect.Value is not null || connect.Children.Count != 1)
        {
            return false;
        }

        var nameNode = connect.Children[0];
        if (nameNode.Value is null || nameNode.Children.Count != 0)
        {
            return false;
        }

        bool sid = nameNode.Name.Equals("SID", StringComparison.OrdinalIgnoreCase);
        bool service = nameNode.Name.Equals("SERVICE_NAME", StringComparison.OrdinalIgnoreCase);
        string database = nameNode.Value.Trim();
        if ((!sid && !service) || database.Length == 0)
        {
            return false;
        }

        descriptor = new StandardDescriptor(protocol, host, port, database, sid);
        return true;
    }

    private static bool TryParseEasyConnect(string raw, out EasyConnectInfo info)
    {
        info = null!;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string text = raw.Trim();
        if (text.StartsWith('(') || text.Contains('(') || text.Contains(')') ||
            text.Contains('?') || text.Contains('=') || text.Any(char.IsWhiteSpace))
        {
            return false;
        }

        string prefix = "";
        if (text.StartsWith('@'))
        {
            prefix = "@";
            text = text[1..];
            if (text.StartsWith("//", StringComparison.Ordinal))
            {
                prefix += "//";
                text = text[2..];
            }
        }
        else if (text.StartsWith("//", StringComparison.Ordinal))
        {
            prefix = "//";
            text = text[2..];
        }

        if (text.Length == 0)
        {
            return false;
        }

        var slash = text.IndexOf('/');
        string authority;
        string? service = null;
        if (slash >= 0)
        {
            authority = text[..slash];
            service = text[(slash + 1)..];
            if (service.Length == 0 || service.Contains('/') || service.Contains(':') || service.Contains('@'))
            {
                return false;
            }
        }
        else
        {
            authority = text;
        }

        if (authority.Length == 0)
        {
            return false;
        }

        string host;
        int? port = null;
        string? legacySid = null;
        if (authority[0] == '[')
        {
            int close = authority.IndexOf(']');
            if (close <= 0)
            {
                return false;
            }

            host = authority[1..close];
            string rest = authority[(close + 1)..];
            if (rest.Length > 0)
            {
                if (!rest.StartsWith(':') || !int.TryParse(rest[1..], out int parsedPort))
                {
                    return false;
                }

                port = parsedPort;
            }
        }
        else
        {
            var pieces = authority.Split(':');
            if (pieces.Length > 3)
            {
                return false;
            }

            host = pieces[0];
            if (pieces.Length == 2)
            {
                if (int.TryParse(pieces[1], out int parsedPort))
                {
                    port = parsedPort;
                }
                else
                {
                    legacySid = pieces[1];
                }
            }
            else if (pieces.Length == 3)
            {
                if (!int.TryParse(pieces[1], out int parsedPort))
                {
                    return false;
                }

                port = parsedPort;
                legacySid = pieces[2];
            }
        }

        if (host.Length == 0 || host.Contains('@') || (port is < 1 or > 65535) ||
            (legacySid is not null && service is not null) ||
            (legacySid is not null && legacySid.Length == 0))
        {
            return false;
        }

        info = new EasyConnectInfo(prefix, host, port ?? 1521, service ?? legacySid, legacySid is not null);
        return true;
    }

    private static void CollectTns(TnsNode node, HashSet<string> hosts, HashSet<int> ports,
        HashSet<string> names, ref bool hasSid, ref bool hasService)
    {
        if (node.Value is not null)
        {
            if (node.Name.Equals("HOST", StringComparison.OrdinalIgnoreCase))
            {
                string host = node.Value.Trim();
                if (host.Length > 0) hosts.Add(host);
            }
            else if (node.Name.Equals("PORT", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(node.Value.Trim(), out int port) && port is > 0 and <= 65535)
                {
                    ports.Add(port);
                }
            }
            else if (node.Name.Equals("SID", StringComparison.OrdinalIgnoreCase))
            {
                hasSid = true;
                string name = node.Value.Trim();
                if (name.Length > 0) names.Add(name);
            }
            else if (node.Name.Equals("SERVICE_NAME", StringComparison.OrdinalIgnoreCase))
            {
                hasService = true;
                string name = node.Value.Trim();
                if (name.Length > 0) names.Add(name);
            }
        }

        foreach (var child in node.Children)
        {
            CollectTns(child, hosts, ports, names, ref hasSid, ref hasService);
        }
    }

    private static string BuildDescriptor(string protocol, string host, int port, string database, bool sid)
    {
        string connect = sid ? $"(SID={database})" : $"(SERVICE_NAME={database})";
        return $"(DESCRIPTION=(ADDRESS=(PROTOCOL={protocol})(HOST={host})(PORT={port}))(CONNECT_DATA={connect}))";
    }
}
