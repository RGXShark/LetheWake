using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using MySqlConnector;

namespace LetheWake.Sink.Doris;

public sealed class DorisStreamLoadSink : IDorisSink, IDisposable
{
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
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }
    }

    public async Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT 1", conn);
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
        var feEndpoints = ParseEndpoints(sink.FeHttpEndpoints);
        var writeEndpoints = ParseEndpoints(sink.DirectToBe && !string.IsNullOrWhiteSpace(sink.BeHttpEndpoints)
            ? sink.BeHttpEndpoints!
            : sink.FeHttpEndpoints);

        if (writeEndpoints.Length == 0)
        {
            throw new InvalidOperationException("No Doris HTTP endpoints configured.");
        }

        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        var maxAttempts = Math.Max(1, sink.MaxRetries + 1);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var baseUrl = writeEndpoints[Interlocked.Increment(ref _endpointCursor) % writeEndpoints.Length];
            var requestUrl = $"{baseUrl.TrimEnd('/')}/api/{Uri.EscapeDataString(sink.Database)}/{Uri.EscapeDataString(table.TargetTable)}/_stream_load";

            try
            {
                using var response = await SendPutWithAuthRedirectAsync(
                    requestUrl, username, password, table, payload, label, compression, temporaryPartitionName, ct);

                var body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Doris Stream Load HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {body}");
                }

                var result = ParseStreamLoadResponse(label, body);
                if (IsSuccessStatus(result.Status))
                {
                    return result;
                }

                throw new InvalidOperationException(
                    $"Doris Stream Load failed (Status={result.Status}, Label={label}): {result.Message}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // On ambiguous timeout/transport failure, query Doris FE get_load_state before retrying.
                if (feEndpoints.Length > 0 && IsAmbiguousTransportError(ex))
                {
                    var state = await TryQueryLoadStateAsync(feEndpoints[0], sink.Database, label, username, password, ct);
                    if (IsFinalSuccessLoadState(state))
                    {
                        return new StreamLoadResult(label, state!, 0, 0, payload.Length, "Confirmed via get_load_state");
                    }
                }

                lastError = ex;
                if (attempt < maxAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
                }
            }
        }

        throw new InvalidOperationException(
            $"Doris Stream Load exhausted {maxAttempts} attempts for label '{label}'.", lastError);
    }

    public async Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken ct)
    {
        var stmt = DorisSqlWriter.WritePartitionFingerprintsQuery(sink.Database, table, fromDay, toDay);
        var results = new List<PartitionFingerprint>();

        await using var conn = new MySqlConnection(BuildMySqlConnectionString(sink));
        await conn.OpenAsync(ct);
        await using var cmd = CreateCommand(conn, stmt, sink.HttpTimeoutSeconds);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var day = DateOnly.FromDateTime(reader.GetDateTime(0));
            var count = reader.GetInt64(1);
            decimal? checksum = reader.IsDBNull(2) ? null : reader.GetDecimal(2);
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
        var tempName = $"tp_{partitionDay:yyyyMMdd}_{DateTimeOffset.UtcNow:HHmmssfff}";
        var stmt = DorisSqlWriter.WriteAddTemporaryPartition(sink.Database, table.TargetTable, tempName, partitionDay);
        await ExecuteDorisNonQueryAsync(sink, stmt, ct);
        return tempName;
    }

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
        try
        {
            await ExecuteDorisNonQueryAsync(sink, stmt, ct);
        }
        catch
        {
            // Best-effort cleanup of abandoned temporary partitions.
        }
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
        var stmt = DorisSqlWriter.WriteListMaterializedViews(sink.Database);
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

            results.Add(new DorisMaterializedViewStatus(
                Name: name,
                Database: sink.Database,
                State: ReadOptionalString(reader, "State") ?? "UNKNOWN",
                SyncWithBaseTable: syncOk,
                RefreshType: ReadOptionalString(reader, "RefreshType") ?? "AUTO",
                LastRefreshState: ReadOptionalString(reader, "LastRefreshState"),
                LastRefreshTime: ReadOptionalString(reader, "LastRefreshTime"),
                LastRefreshDuration: ReadOptionalString(reader, "LastRefreshDuration"),
                ErrorMessage: ReadOptionalString(reader, "ErrorMsg")));
        }

        return results;
    }

    public async Task ExecuteDorisSqlAsync(
        DorisSinkConfig sink,
        string sql,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        await ExecuteDorisNonQueryAsync(sink, new SqlStatement(sql, []), ct);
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

    private async Task<string?> TryQueryLoadStateAsync(
        string feBaseUrl,
        string database,
        string label,
        string username,
        string password,
        CancellationToken ct)
    {
        try
        {
            var url = $"{feBaseUrl.TrimEnd('/')}/api/{Uri.EscapeDataString(database)}/get_load_state?label={Uri.EscapeDataString(label)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var authBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            return ParseLoadStateResponse(json);
        }
        catch
        {
            return null;
        }
    }

    public static string? ParseLoadStateResponse(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        if (root.TryGetProperty("state", out var stateEl))
        {
            return stateEl.GetString();
        }

        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.String)
        {
            return dataEl.GetString();
        }

        return null;
    }

    private static bool IsFinalSuccessLoadState(string? state)
    {
        return state is not null &&
               (state.Equals("VISIBLE", StringComparison.OrdinalIgnoreCase) ||
                state.Equals("COMMITTED", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAmbiguousTransportError(Exception ex)
    {
        return ex is HttpRequestException or TaskCanceledException or IOException;
    }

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

        var validColumns = table.Columns.Select(c => NameGuard.ValidateIdentifier(c, "column"));
        var columnHeader = string.Join(",", validColumns) + ",__DORIS_DELETE_SIGN__";
        request.Headers.TryAddWithoutValidation("columns", columnHeader);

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

        var label = root.TryGetProperty("Label", out var labelEl) ? labelEl.GetString() ?? fallbackLabel : fallbackLabel;
        var status = root.TryGetProperty("Status", out var statusEl) ? statusEl.GetString() ?? "Fail" : "Fail";
        var loaded = root.TryGetProperty("NumberLoadedRows", out var loadedEl) ? loadedEl.GetInt64() : 0L;
        var filtered = root.TryGetProperty("NumberFilteredRows", out var filteredEl) ? filteredEl.GetInt64() : 0L;
        var bytes = root.TryGetProperty("LoadBytes", out var bytesEl) ? bytesEl.GetInt64() : 0L;
        var message = root.TryGetProperty("Message", out var msgEl) ? msgEl.GetString() : null;

        return new StreamLoadResult(label, status, loaded, filtered, bytes, message);
    }

    private static bool IsSuccessStatus(string status)
    {
        return status.Equals("Success", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Publish Timeout", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Label Already Exists", StringComparison.OrdinalIgnoreCase);
    }
}
