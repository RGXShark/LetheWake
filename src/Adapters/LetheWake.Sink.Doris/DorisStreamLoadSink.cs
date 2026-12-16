using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using MySqlConnector;

namespace LetheWake.Sink.Doris;

public sealed class DorisStreamLoadSink : IDorisSink, INamedPartitionSink, IDisposable, ITableCatalog<DorisSinkConfig>, IDestinationTableCreator
{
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
    private int _endpointCursor;

    public DorisStreamLoadSink(HttpClient? httpClient = null)
    {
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
    {
        var endpoints = ParseEndpoints(sink.DirectToBe && !string.IsNullOrWhiteSpace(sink.BeHttpEndpoints)
            ? sink.BeHttpEndpoints
            : sink.FeHttpEndpoints);
        if (endpoints.Length == 0)
        {
            throw new InvalidOperationException("missing_load_endpoint");
        }

        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        var index = (uint)Interlocked.Increment(ref _endpointCursor) % endpoints.Length;
        var baseUrl = endpoints[index].TrimEnd('/');
        var requestUrl = $"{baseUrl}/api/{Uri.EscapeDataString(sink.Database)}/{Uri.EscapeDataString(table.TargetTable)}/_stream_load";

        StreamLoadResult receipt;
        using var send = CreateDeadline(sink, ct);
        try
        {
            using var response = await SendPutWithAuthRedirectAsync(
                requestUrl, username, password, table, payload, label, compression, temporaryPartitionName, send.Token);
            response.EnsureSuccessStatusCode();
            receipt = ParseStreamLoadResponse(label, await response.Content.ReadAsStringAsync(send.Token));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsAmbiguousTransportError(ex))
        {
            // An interrupted PUT may already have committed on the server. Do not
            // issue a second PUT before the original transaction is reconciled.
            receipt = Unknown(label, $"load_response_unavailable: {ex.GetType().Name}");
        }

        if (!StringComparer.Ordinal.Equals(label, receipt.Label) || receipt.State == LoadState.Failed)
        {
            return receipt;
        }

        if (receipt.State == LoadState.Visible && HasCounts(receipt))
        {
            return receipt;
        }

        var verified = await QueryLoadAsync(sink, label, ct);
        return LoadEvidence.Combine(receipt, verified);
    }

    public async Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var endpoints = ParseEndpoints(sink.FeHttpEndpoints);
        if (endpoints.Length == 0)
        {
            return Unknown(label, "missing_load_state_endpoint");
        }

        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        var attempts = Math.Clamp(sink.MaxRetries, 0, 60) + 1;
        var result = Unknown(label, null);
        using var deadline = CreateDeadline(sink, ct);
        try
        {
            for (var i = 0; i < attempts; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(Math.Min(1000, 100 * i), deadline.Token);
                }

                var response = await ReadLoadStateAsync(endpoints[i % endpoints.Length], sink.Database,
                    label, username, password, deadline.Token);
                result = LoadEvidence.Combine(result, response);
                if (result.Message == LoadEvidence.Conflict) break;
                if (result.State == LoadState.Failed)
                {
                    break;
                }
                if (result.State == LoadState.Visible)
                {
                    if (sink.ReadStreamLoadHistory && !HasCounts(result))
                    {
                        result = await WithLoadHistoryAsync(sink, result, deadline.Token);
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return result with { Message = "load_verification_timeout" };
        }

        return result;
    }

    private static CancellationTokenSource CreateDeadline(DorisSinkConfig sink, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(sink.HttpTimeoutSeconds, 1, 259200)));
        return deadline;
    }

    private static bool HasCounts(StreamLoadResult receipt) =>
        receipt.LoadedRows.HasValue && receipt.FilteredRows.HasValue;

    private static StreamLoadResult Unknown(string label, string? message) =>
        new(label, "UNKNOWN", null, null, 0, message, LoadState.Pending, ConfirmedBy: "get_load_state");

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

    private async Task<StreamLoadResult> ReadLoadStateAsync(
        string feBaseUrl,
        string database,
        string label,
        string username,
        string password,
        CancellationToken ct)
    {
        var url = $"{feBaseUrl.TrimEnd('/')}/api/{Uri.EscapeDataString(database)}/get_load_state?label={Uri.EscapeDataString(label)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var authBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var status = ReadLoadState(root);
            if (status is null)
            {
                return Unknown(label, "load_state_unavailable");
            }

            var reportedLabel = ReadString(root, "Label") ?? ReadString(root, "label");
            if (reportedLabel is not null && !StringComparer.Ordinal.Equals(label, reportedLabel))
            {
                return Unknown(label, "load_state_label_mismatch");
            }

            var state = status.ToUpperInvariant() switch
            {
                "VISIBLE" => LoadState.Visible,
                "COMMITTED" => LoadState.Committed,
                "ABORTED" => LoadState.Failed,
                _ => LoadState.Pending
            };
            return new StreamLoadResult(label, status, ReadCount(root, "NumberLoadedRows"),
                ReadCount(root, "NumberFilteredRows"), ReadCount(root, "LoadBytes") ?? 0,
                ReadString(root, "msg"), state, ConfirmedBy: "get_load_state",
                TotalRows: ReadCount(root, "NumberTotalRows"), UnselectedRows: ReadUnselectedRows(root));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsAmbiguousTransportError(ex))
        {
            return Unknown(label, $"load_state_unavailable: {ex.GetType().Name}");
        }
    }

    private static async Task<StreamLoadResult> WithLoadHistoryAsync(
        DorisSinkConfig sink, StreamLoadResult result, CancellationToken ct)
    {
        // SHOW STREAM LOAD is opt-in on Doris. Never infer row counters from a state-only receipt.
        var stmt = DorisLoadSqlWriter.WriteLoadHistory(sink.Database, result.Label);
        try
        {
            await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
            await conn.OpenAsync(ct);
            await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            StreamLoadResult? verified = null;
            while (await reader.ReadAsync(ct))
            {
                var name = ReadOptionalString(reader, "Label");
                var db = ReadOptionalString(reader, "Db");
                var table = ReadOptionalString(reader, "Table");
                var status = ReadOptionalString(reader, "Status");
                if (!string.Equals(name, result.Label, StringComparison.Ordinal) ||
                    !string.Equals(db, sink.Database, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(table) ||
                    !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (verified is not null)
                {
                    return result with { Message = "ambiguous_load_history" };
                }
                long? Count(string column) =>
                    long.TryParse(ReadOptionalString(reader, column), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                        ? n : null;
                verified = LoadEvidence.Combine(result, result with
                {
                    LoadedRows = Count("LoadedRows"),
                    FilteredRows = Count("FilteredRows"),
                    TotalRows = Count("TotalRows"),
                    UnselectedRows = Count("UnselectedRows"),
                    LoadBytes = Count("LoadBytes") ?? result.LoadBytes,
                    TargetTable = table,
                    ConfirmedBy = "show_stream_load"
                });
            }
            return verified ?? (result with { Message = "load_history_missing" });
        }
        catch (MySqlException ex) when (!ct.IsCancellationRequested)
        {
            return result with { Message = $"load_history_unavailable: {ex.Number}" };
        }
    }

    public static string? ParseLoadStateResponse(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        return ReadLoadState(doc.RootElement);
    }

    private static string? ReadLoadState(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            (root.TryGetProperty("code", out _) && ReadCount(root, "code") != 0))
        {
            return null;
        }

        return ReadString(root, "state") ?? ReadString(root, "data");
    }

    private static string? ReadString(JsonElement root, string field) =>
        root.TryGetProperty(field, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() : null;

    private static long? ReadCount(JsonElement root, string field)
    {
        if (!root.TryGetProperty(field, out var value))
        {
            return null;
        }
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var textNumber) => textNumber,
            _ => null
        };
    }

    private static long? ReadUnselectedRows(JsonElement root) =>
        ReadCount(root, "NumberUnselectedRows") ?? ReadCount(root, "NumberUnSelectedRows");

    private static bool IsAmbiguousTransportError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or JsonException or TimeoutException;

    private async Task<HttpResponseMessage> SendPutWithAuthRedirectAsync(
        string url,
        string username,
        string password,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        CancellationToken ct)
    {
        using var initialRequest = BuildStreamLoadRequest(
            url, username, password, table, payload, label, compression, temporaryPartitionName);

        var response = await _httpClient.SendAsync(initialRequest, HttpCompletionOption.ResponseContentRead, ct);
        if (response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.Found or HttpStatusCode.MovedPermanently)
        {
            var redirectUri = response.Headers.Location
                ?? throw new InvalidOperationException("Doris FE returned a redirect without a Location header.");
            response.Dispose();

            var absoluteUrl = redirectUri.IsAbsoluteUri
                ? redirectUri.ToString()
                : new Uri(new Uri(url), redirectUri).ToString();

            using var redirectedRequest = BuildStreamLoadRequest(
                absoluteUrl, username, password, table, payload, label, compression, temporaryPartitionName);
            return await _httpClient.SendAsync(redirectedRequest, HttpCompletionOption.ResponseContentRead, ct);
        }

        return response;
    }

    private static HttpRequestMessage BuildStreamLoadRequest(
        string url,
        string username,
        string password,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url);
        var authBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
        request.Headers.ExpectContinue = true;

        request.Headers.TryAddWithoutValidation("label", label);
        request.Headers.TryAddWithoutValidation("format", "csv");
        request.Headers.TryAddWithoutValidation("column_separator", "\\x01");
        request.Headers.TryAddWithoutValidation("line_delimiter", "\\x02");
        request.Headers.TryAddWithoutValidation("merge_type", "MERGE");
        request.Headers.TryAddWithoutValidation("strict_mode", "true");
        request.Headers.TryAddWithoutValidation("max_filter_ratio", "0");
        var mapping = DorisLoadSqlWriter.WriteMergeHeaders(table.Columns);
        request.Headers.TryAddWithoutValidation("columns", mapping.Columns);
        request.Headers.TryAddWithoutValidation("delete", mapping.DeleteCondition);

        if (compression == CompressionKind.Gzip)
        {
            request.Headers.TryAddWithoutValidation("compress_type", "gz");
        }
        else if (compression == CompressionKind.Zstd)
        {
            request.Headers.TryAddWithoutValidation("compress_type", "zstd");
        }

        if (!string.IsNullOrWhiteSpace(temporaryPartitionName))
        {
            request.Headers.TryAddWithoutValidation(
                "temporary_partitions", NameGuard.ValidateIdentifier(temporaryPartitionName, "temporary partition"));
        }

        request.Content = new ReadOnlyMemoryContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return request;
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
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("invalid_load_response");
        }

        var label = ReadString(root, "Label") ?? fallbackLabel;
        var status = ReadString(root, "Status") ?? "UNKNOWN";
        var existing = ReadString(root, "ExistingJobStatus");
        var duplicate = status.Equals("Label Already Exists", StringComparison.OrdinalIgnoreCase);
        var state = status.ToUpperInvariant() switch
        {
            "SUCCESS" => LoadState.Visible,
            "FAIL" => LoadState.Failed,
            "PUBLISH TIMEOUT" => LoadState.Committed,
            "LABEL ALREADY EXISTS" when string.Equals(existing, "FINISHED", StringComparison.OrdinalIgnoreCase)
                => LoadState.Committed,
            _ => LoadState.Pending
        };
        var message = ReadString(root, "Message");
        if (!StringComparer.Ordinal.Equals(label, fallbackLabel))
        {
            state = LoadState.Pending;
            message = "load_label_mismatch";
        }

        // A duplicate PUT's counters describe the duplicate request, not the original batch.
        return new StreamLoadResult(label, status,
            duplicate ? null : ReadCount(root, "NumberLoadedRows"),
            duplicate ? null : ReadCount(root, "NumberFilteredRows"),
            ReadCount(root, "LoadBytes") ?? 0, message, state, existing, "stream_load",
            duplicate ? null : ReadCount(root, "NumberTotalRows"),
            duplicate ? null : ReadUnselectedRows(root));
    }
}
