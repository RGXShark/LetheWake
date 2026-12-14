using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;
using LetheWake.PluginHost;
using LetheWake.Sink.Doris;
using LetheWake.Sources.MySql;
using LetheWake.Storage.Sqlite;
using MySqlConnector;

internal static class WideBench
{
    private const int Count = 500_000;
    private const string Source = "LW_PERF_WIDE";
    private static readonly DateTime s_day = new(2026, 12, 1);
    private static readonly string[] s_raw = ["N", "P", "S"];
    private static readonly string[] s_mapped = ["new", "paid", "shipped"];

    public static async Task RunAsync(string mode)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (mode is not ("seed" or "plain" or "builtin" or "external")) throw new ArgumentException("wide_mode");
        var settings = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_MYSQL") ?? "");
        if (settings.Server != "127.0.0.1" || settings.UserID != "lw_qa" || settings.Database != "lw_qa" || settings.Port != 23306)
            throw new InvalidOperationException("dedicated_source_required");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = timeout.Token;
        await using var input = new MySqlConnection(settings.ConnectionString);
        await input.OpenAsync(ct);
        if (mode == "seed")
        {
            await SeedAsync(input, ct);
            var sourceAudit = await VerifyAsync(input, Source, false, true, ct);
            Console.WriteLine($"Verified {Count} synthetic source rows, SHA-256={sourceAudit}");
            return;
        }

        var id = "wide_" + mode + "_" + Guid.NewGuid().ToString("N")[..8];
        var db = IsolatedRun.Database;
        var table = new TableSyncConfig
        {
            Name = id, SourceName = "qa", SourceTable = Source, TargetTable = id, PrimaryKeys = ["ID"],
            Columns = ["ID", "CREATED", "QTY", "AMOUNT", "WIDE_NUMBER", "STATE_CODE", "CUSTOMER_ID",
                "SKU", "REGION", "NOTE", "OPTIONAL_NOTE", "UPDATED"],
            UpdateTimeColumn = "UPDATED", Parallelism = 4, WriteParallelism = 2,
            BatchRowCount = 50_000, MaxBatchBytes = 8 * 1024 * 1024,
            Transforms = mode switch
            {
                "builtin" => [new("lethewake.map", JsonSerializer.SerializeToElement(new
                {
                    column = "STATE_CODE", values = new { N = "new", P = "paid", S = "shipped" }
                }))],
                "external" => [new("example.status.map", JsonSerializer.SerializeToElement(new { Column = "STATE_CODE" }))],
                _ => []
            }
        };
        var source = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = "LW_QA_MYSQL", CommandTimeoutSeconds = 300
        };
        var config = new LetheWakeConfig
        {
            ProjectName = "wide", StateDbPath = Path.Combine(AppContext.BaseDirectory, id + ".db"),
            Sources = new() { ["qa"] = source }, Tables = [table],
            Doris = new DorisSinkConfig
            {
                QueryHost = "127.0.0.1", QueryPort = 29030, Database = db, Username = "root",
                FeHttpEndpoints = "http://127.0.0.1:28030", BeHttpEndpoints = "http://127.0.0.1:28040",
                DirectToBe = true, MaxRetries = 0, HttpTimeoutSeconds = 180, Compression = CompressionKind.Zstd
            }
        };
        using var packages = mode == "external" ? PluginCatalog.Load(Path.Combine(IsolatedRun.Evidence, "plugins")) : null;
        var external = packages?.Entries.Single();
        if (packages is not null && (packages.Diagnostics.Count != 0 || external?.Descriptor.Id != "example.status.map"))
            throw new InvalidOperationException("external_status_not_loaded");
        using var handler = new MeasureHandler(0);
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
        using var target = new DorisStreamLoadSink(http);
        using var registry = ConnectorRegistry.Create([new MySqlSourceAdapter()], target, packages);
        var engine = new SyncEngineService(registry, new SqliteStateStore(config.StateDbPath));
        await using var output = new MySqlConnection("Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;");
        await output.OpenAsync(ct);
        await ExecAsync(output, $"CREATE DATABASE IF NOT EXISTS {db}", ct);
        var schema = await engine.DescribeTableAsync(config, table, ct);
        var ddl = PlanCompiler.Ddl(config, table, schema, registry)
            .Replace("PROPERTIES (", "PROPERTIES (\"replication_num\"=\"1\",");
        await ExecAsync(output, ddl, ct);
        Console.WriteLine($"Wide {mode} {id}, provider={external?.Descriptor.Id} hash={external?.Digest}");
        using var process = Process.GetCurrentProcess();
        var allocated = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        var report = await engine.RunTableSyncAsync(config, table, SyncMode.Full, ct);
        clock.Stop();
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        process.Refresh();
        var peak = process.PeakWorkingSet64;
        if (!report.Succeeded || report.RowsRead != Count || report.RowsLoaded != Count || report.RowsSkippedByTransform != 0)
            throw new InvalidOperationException($"wide_load_failed {report.ErrorMessage}");
        var hash = await VerifyAsync(output, db + "." + id, mode != "plain", false, ct);
        var puts = handler.Durations.Order().ToArray();
        var result = new
        {
            mode, id, utc = DateTime.UtcNow, version = typeof(SyncEngineService).Assembly.ManifestModule.ModuleVersionId,
            package = external?.PackageId, packageVersion = external?.PackageVersion, digest = external?.Digest,
            columnCount = table.Columns.Count, rows = Count, fullRowSha256 = hash, report,
            seconds = clock.Elapsed.TotalSeconds, rowsPerSecond = Count / clock.Elapsed.TotalSeconds,
            allocatedMiB = allocated / 1048576d, peakMiB = peak / 1048576d, httpPuts = puts.Length,
            putP95ms = puts[(int)Math.Ceiling(.95 * puts.Length) - 1], parallelPuts = handler.MaxParallel,
            success = true
        };
        var path = Path.Combine(IsolatedRun.Evidence, id + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {mode} verified all {Count} rows at {result.rowsPerSecond:F0}/s SHA-256={hash}");
        Console.WriteLine(path);
    }

    private static async Task SeedAsync(MySqlConnection connection, CancellationToken ct)
    {
        await ExecAsync(connection, $"""
            CREATE TABLE {Source} (
                ID BIGINT PRIMARY KEY, CREATED DATETIME(6) NOT NULL, QTY INT NOT NULL,
                AMOUNT DECIMAL(18,4), WIDE_NUMBER DECIMAL(38,0), STATE_CODE VARCHAR(16),
                CUSTOMER_ID BIGINT NOT NULL, SKU VARCHAR(40), REGION VARCHAR(32),
                NOTE VARCHAR(400), OPTIONAL_NOTE VARCHAR(40), UPDATED DATETIME(6) NOT NULL
            ) ENGINE=InnoDB CHARACTER SET utf8mb4
            """, ct);
        var digits = "(" + string.Join(" UNION ALL ", Enumerable.Range(0, 10).Select(i => $"SELECT {i} AS d")) + ")";
        for (var offset = 0; offset < Count; offset += 100_000)
        {
            await ExecAsync(connection, $"""
                INSERT INTO {Source}
                SELECT n, '2026-12-01 00:00:00', MOD(n,1000), n/10000,
                    CONCAT('12345678901234567890123456789012',LPAD(n,6,'0')),
                    ELT(1+MOD(n,3),'N','P','S'),9000000+n,CONCAT('SKU-',n),'华南',
                    CONCAT('中文工单|',REPEAT(MD5(CAST(n AS CHAR)),8)),
                    CASE MOD(n,3) WHEN 0 THEN NULL WHEN 1 THEN '' ELSE '批次' END,
                    TIMESTAMPADD(MICROSECOND,n,'2026-12-01 00:00:00.000000')
                FROM (SELECT {offset}+a.d*10000+b.d*1000+c.d*100+d.d*10+e.d+1 AS n
                    FROM {digits} a CROSS JOIN {digits} b CROSS JOIN {digits} c CROSS JOIN {digits} d CROSS JOIN {digits} e) q
                ORDER BY n
                """, ct);
        }
    }

    private static async Task ExecAsync(MySqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string> VerifyAsync(MySqlConnection connection, string table, bool mapped, bool source, CancellationToken ct)
    {
        var cast = source ? "CHAR" : "STRING";
        await using var cmd = new MySqlCommand($"""
            SELECT ID, CREATED, QTY, AMOUNT, CAST(WIDE_NUMBER AS {cast}), STATE_CODE,
                CUSTOMER_ID, SKU, REGION, NOTE, OPTIONAL_NOTE, UPDATED FROM {table} ORDER BY ID
            """, connection) { CommandTimeout = 300 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int row = 0;
        while (await reader.ReadAsync(ct))
        {
            row++;
            var digest = Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes(row.ToString(CultureInfo.InvariantCulture))));
            var note = "中文工单|" + string.Concat(Enumerable.Repeat(digest, 8));
            var optional = row % 3 == 0 ? null : row % 3 == 1 ? "" : "批次";
            var status = (mapped ? s_mapped : s_raw)[row % 3];
            var wide = "12345678901234567890123456789012" + row.ToString("D6");
            if (reader.GetInt64(0) != row || reader.GetDateTime(1) != s_day || reader.GetInt32(2) != row % 1000 ||
                reader.GetDecimal(3) != row / 10000m || reader.GetString(4) != wide || reader.GetString(5) != status ||
                reader.GetInt64(6) != 9000000 + row || reader.GetString(7) != "SKU-" + row || reader.GetString(8) != "华南" ||
                reader.GetString(9) != note || (reader.IsDBNull(10) ? null : reader.GetString(10)) != optional ||
                reader.GetDateTime(11) != s_day.AddTicks(row * 10))
                throw new InvalidOperationException($"wide_row_mismatch {row}");
            // Hash the database values after comparing each to the independent fixture formula.
            hash.AppendData(Encoding.UTF8.GetBytes(
                $"{reader.GetInt64(0)}|{reader.GetDateTime(1).Ticks}|{reader.GetInt32(2)}|{reader.GetDecimal(3):F4}|{reader.GetString(4)}|{reader.GetString(5)}|" +
                $"{reader.GetInt64(6)}|{reader.GetString(7)}|{reader.GetString(8)}|{reader.GetString(9)}|{(reader.IsDBNull(10) ? "<null>" : reader.GetString(10))}|{reader.GetDateTime(11).Ticks}\n"));
        }
        if (row != Count) throw new InvalidOperationException($"wide_count_mismatch {row}");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
