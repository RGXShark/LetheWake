using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using MySqlConnector;

namespace LetheWake.Sink.Doris;

public sealed partial class DorisStreamLoadSink : IDorisSink, IDorisTransportDetailProvider, INamedPartitionSink, IDisposable, ITableCatalog<DorisSinkConfig>, IDestinationTableCreator, IRunCompressionCapabilityProbe, ITargetReadinessProbe
{
    /// <summary>
    /// Run-level compression capability probe: a read-only SHOW BACKENDS through the sink's
    /// <see cref="IDorisSqlQueryExecutor"/>. Evidence is returned fully (including the conservative
    /// version support mapping); permission-limited and unavailable probes are distinct evidence
    /// states consumed by <see cref="RunCompressionResolver"/>.
    /// </summary>
    public async Task<DorisCompressionEvidence?> ProbeAsync(DorisSinkConfig sink, CancellationToken ct)
    {
        var outcome = await ProbeCompressionCapabilityAsync(sink, DorisCompressionVersionSupport.Resolve, null, ct);
        return outcome.Evidence;
    }

    public Task CreateMissingTableAsync(DorisSinkConfig config, SqlStatement generatedDefinition, CancellationToken ct) =>
        ExecuteDorisNonQueryAsync(config, generatedDefinition, ct);

    public async Task<IReadOnlyList<string>> ListTablesAsync(DorisSinkConfig config, string? schema, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(BuildMySqlConnectionString(config));
        await connection.OpenAsync(ct);
        await using var command = CreateCommand(connection, DorisLoadSqlWriter.ListTables(), config.HttpTimeoutSeconds);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tables = new List<string>();
        while (tables.Count < 500 && await reader.ReadAsync(ct))
            tables.Add(reader.GetString(0));
        return tables;
    }

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IDiagnosticEventSink? _diagnosticSink;
    private readonly IDorisSqlQueryExecutor _sqlQuery;
    private int _endpointCursor;

    public DorisStreamLoadSink(
        HttpClient? httpClient = null,
        IDiagnosticEventSink? diagnosticEvents = null,
        IDorisSqlQueryExecutor? sqlQuery = null)
    {
        _diagnosticSink = diagnosticEvents;
        _sqlQuery = sqlQuery ?? new DorisMySqlQueryExecutor();
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            // Disable automatic redirect because HttpClient strips Basic Auth headers when
            // Doris FE redirects (307) Stream Load PUT requests to a BE host.
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            _httpClient = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttpClient = true;
        }
    }

    public async Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, DorisLoadSqlWriter.WriteProbe(), sink.HttpTimeoutSeconds);
        _ = await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<StreamLoadResult> WriteStreamLoadAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        CancellationToken ct)
        => (await WriteStreamLoadDetailedAsync(sink, table, payload, label, compression, temporaryPartitionName, ct))
            .Receipt;

    public async Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct)
        => (await QueryLoadDetailedAsync(sink, label, ct)).Receipt;

    public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken ct)
    {
        var stmt = DorisSqlWriter.WritePartitionFingerprintsQuery(sink.Database, table, fromDay, toDay);
        return ReadFingerprintsAsync(sink, stmt, ct);
    }

    public Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly day,
        string temporaryPartitionName,
        CancellationToken ct)
    {
        var temp = NameGuard.ValidateIdentifier(temporaryPartitionName, "temporary partition");
        var stmt = DorisSqlWriter.WritePartitionFingerprintsQuery(sink.Database, table, day, day, temp);
        return ReadFingerprintsAsync(sink, stmt, ct);
    }

    public async Task<bool?> TemporaryPartitionExistsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        string temporaryPartitionName,
        CancellationToken ct)
    {
        var temp = NameGuard.ValidateIdentifier(temporaryPartitionName, "temporary partition");
        var stmt = DorisLoadSqlWriter.WriteTemporaryPartitions(sink.Database, table.TargetTable);

        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var ordinal = reader.GetOrdinal("PartitionName");
        while (await reader.ReadAsync(ct))
        {
            if (string.Equals(reader.GetString(ordinal), temp, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<IReadOnlyList<PartitionFingerprint>> ReadFingerprintsAsync(
        DorisSinkConfig sink, SqlStatement stmt, CancellationToken ct)
    {
        var results = new List<PartitionFingerprint>();

        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);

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

    public async Task<string> CreateTemporaryPartitionAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct)
    {
        var tempName = $"tp_{partitionDay:yyyyMMdd}_{Guid.NewGuid():N}";
        await CreateNamedPartitionAsync(sink, table, partitionDay, tempName, ct);
        return tempName;
    }

    public Task CreateNamedPartitionAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct) =>
        ExecuteDorisNonQueryAsync(sink, DorisSqlWriter.WriteAddTemporaryPartition(sink.Database, table.TargetTable, name, day), ct);

    public async Task ReplacePartitionWithTemporaryAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly partitionDay,
        string temporaryPartitionName,
        CancellationToken ct)
    {
        var formalPartition = await ResolveFormalPartitionNameAsync(sink, table, partitionDay, ct);
        if (formalPartition is null)
        {
            formalPartition = $"p{partitionDay:yyyyMMdd}";
            var addStmt = DorisSqlWriter.WriteAddFormalPartitionIfNotExists(
                sink.Database, table.TargetTable, formalPartition, partitionDay);
            await ExecuteDorisNonQueryAsync(sink, addStmt, ct);
        }

        var replaceStmt = DorisSqlWriter.WriteReplacePartition(
            sink.Database, table.TargetTable, formalPartition, temporaryPartitionName);
        await ExecuteDorisNonQueryAsync(sink, replaceStmt, ct);
    }

    public async Task DropTemporaryPartitionIfExistsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        string temporaryPartitionName,
        CancellationToken ct)
    {
        var stmt = DorisSqlWriter.WriteDropTemporaryPartitionIfExists(
            sink.Database, table.TargetTable, temporaryPartitionName);
        // The repair coordinator records cleanup failures and retries them after restart.
        await ExecuteDorisNonQueryAsync(sink, stmt, ct);
    }

    public async Task RefreshMaterializedViewsAsync(
        DorisSinkConfig sink,
        IReadOnlyList<string> materializedViews,
        CancellationToken ct)
    {
        foreach (var mv in materializedViews)
        {
            if (string.IsNullOrWhiteSpace(mv))
            {
                continue;
            }

            var stmt = DorisSqlWriter.WriteRefreshMaterializedView(sink.Database, mv);
            await ExecuteDorisNonQueryAsync(sink, stmt, ct);
        }
    }

    public async Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(
        DorisSinkConfig sink,
        CancellationToken ct)
    {
        var stmt = DorisLoadSqlWriter.WriteListMaterializedViews(sink.Database);
        var results = new List<DorisMaterializedViewStatus>();

        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            var name = ReadOptionalString(reader, "Name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var syncText = ReadOptionalString(reader, "SyncWithBaseTable");
            var syncOk = string.Equals(syncText, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(syncText, "1", StringComparison.OrdinalIgnoreCase);
            var finished = long.TryParse(ReadOptionalString(reader, "FinishEpoch"), CultureInfo.InvariantCulture,
                out var epoch) && epoch > 0
                ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToString("O", CultureInfo.InvariantCulture)
                : null;

            results.Add(new DorisMaterializedViewStatus(
                Name: name,
                Database: sink.Database,
                State: ReadOptionalString(reader, "State") ?? "UNKNOWN",
                SyncWithBaseTable: syncOk,
                RefreshType: ReadOptionalString(reader, "RefreshType") ?? "AUTO",
                LastRefreshState: ReadOptionalString(reader, "LastRefreshState"),
                LastRefreshTime: finished,
                LastRefreshDuration: ReadOptionalString(reader, "LastRefreshDuration"),
                ErrorMessage: ReadOptionalString(reader, "ErrorMsg")));
        }

        return results;
    }

    public async Task ExecuteWideTableCommandAsync(
        DorisSinkConfig sink,
        WideTableConfig definition,
        CancellationToken ct)
    {
        foreach (var command in DorisSqlWriter.WriteWideTableCommands(sink.Database, definition))
        {
            await ExecuteDorisNonQueryAsync(sink, command, ct);
        }
    }

    public async Task DropMaterializedViewIfExistsAsync(
        DorisSinkConfig sink,
        string materializedViewName,
        CancellationToken ct)
    {
        var sql = DorisSqlWriter.WriteDropMaterializedView(sink.Database, materializedViewName);
        await ExecuteDorisNonQueryAsync(sink, new SqlStatement(sql, []), ct);
    }

    public async Task<WideTablePreviewResult> PreviewWideTableAsync(
        DorisSinkConfig sink,
        string wideTableName,
        int limit,
        CancellationToken ct)
    {
        var stmt = DorisSqlWriter.WritePreviewWideTable(sink.Database, wideTableName, limit);
        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var columns = new string[reader.FieldCount];
        for (var i = 0; i < reader.FieldCount; i++)
        {
            columns[i] = reader.GetName(i);
        }

        var rows = new List<object?[]>();
        while (await reader.ReadAsync(ct))
        {
            var vals = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                vals[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(vals);
        }

        return new WideTablePreviewResult(wideTableName, columns, rows);
    }

    private static string? ReadOptionalString(MySqlDataReader reader, string columnName)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (reader.GetName(i).Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<string?> ResolveFormalPartitionNameAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct)
    {
        var stmt = DorisSqlWriter.WriteShowPartitions(sink.Database, table.TargetTable);

        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var nameOrdinal = reader.GetOrdinal("PartitionName");
        var rangeOrdinal = reader.GetOrdinal("Range");

        while (await reader.ReadAsync(ct))
        {
            var rangeText = reader.IsDBNull(rangeOrdinal) ? string.Empty : reader.GetString(rangeOrdinal);
            if (DorisPartitionRangeParser.MatchesLowerBoundDay(rangeText, partitionDay))
            {
                return reader.GetString(nameOrdinal);
            }
        }

        return null;
    }

    private async Task ExecuteDorisNonQueryAsync(DorisSinkConfig sink, SqlStatement stmt, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static MySqlCommand CreateCommand(MySqlConnection conn, SqlStatement stmt, int timeoutSeconds)
    {
        var cmd = new MySqlCommand(stmt.Sql, conn) { CommandTimeout = timeoutSeconds };
        foreach (var param in stmt.Parameters)
        {
            cmd.Parameters.AddWithValue(param.Name, param.Value ?? DBNull.Value);
        }

        return cmd;
    }

    private static string BuildMySqlConnectionString(DorisSinkConfig sink)
    {
        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        var builder = new MySqlConnectionStringBuilder
        {
            Server = sink.QueryHost,
            Port = (uint)sink.QueryPort,
            UserID = username,
            Password = password,
            Database = sink.Database,
            AllowUserVariables = true,
            ConnectionTimeout = 30
        };
        return builder.ConnectionString;
    }

    private static string[] ParseEndpoints(string raw)
    {
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         e.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? e
                : $"http://{e}")
            .ToArray();
    }

    public static StreamLoadResult ParseStreamLoadResponse(string fallbackLabel, string jsonBody)
        => DorisResponseParser.ParseStreamLoad(fallbackLabel, jsonBody).Receipt;
}
