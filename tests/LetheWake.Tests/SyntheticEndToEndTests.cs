using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Notifications;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using LetheWake.Host.Web;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace LetheWake.Tests;

/// <summary>
/// Full-stack synthetic end-to-end verification covering L1, L2, L3, and L4:
/// - Real SQLite-backed synthetic MES source database (base table + MLOG$_ table)
/// - Real loopback HTTP Doris FE (307 redirect + get_load_state) & BE (Zstd Stream Load + Unique Key MoW + temp partition atomic swap)
/// - Real loopback Webhook Alert receiver
/// - Real ASP.NET Core LetheWake.Host.Web REST API + redacted config + tasks + logs + watchdog endpoints
/// </summary>
public sealed class SyntheticEndToEndTests(ITestOutputHelper output)
{
    [Fact]
    public async Task FullLifecycle_SyntheticMesDb_To_LoopbackDoris_And_WebConsole_PassesEndToEnd()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"lethewake_synth_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var sourceDbPath = Path.Combine(workDir, "synthetic_mes_source.db");
        var stateDbPath = Path.Combine(workDir, "lethewake.state.db");

        var today = DateOnly.FromDateTime(DateTime.Now);
        var histDay = today.AddDays(-3);
        var totalSeedRows = 20_000;

        await using var dorisCluster = new SyntheticDorisCluster();
        dorisCluster.Start();

        await using var webhookServer = new SyntheticWebhookServer();
        webhookServer.Start();

        try
        {
            // 1. Seed a real relational synthetic MES database with 20,000 rows across 5 daily partitions + MLOG$_ table
            var t0 = Stopwatch.StartNew();
            var sourceDb = new SyntheticMesDatabase(sourceDbPath);
            await sourceDb.SeedAsync(totalSeedRows, today);
            var seedMs = t0.Elapsed.TotalMilliseconds;

            var stateStore = new SqliteStateStore(stateDbPath);
            using var realDorisHttp = new DorisStreamLoadSink();
            var hybridDorisSink = new HybridLoopbackDorisSink(realDorisHttp, dorisCluster);
            using var webhookNotifier = new WebhookAlertNotifier();
            var engine = new SyncEngineService([sourceDb], hybridDorisSink, stateStore, webhookNotifier);

            var config = new LetheWakeConfig
            {
                ProjectName = "synthetic-mes",
                Language = "zh-CN",
                StateDbPath = stateDbPath,
                Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mes_synth"] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
                },
                Doris = new DorisSinkConfig
                {
                    FeHttpEndpoints = dorisCluster.FeUrl,
                    BeHttpEndpoints = dorisCluster.BeUrl,
                    DirectToBe = false, // Exercise real FE -> BE 307 redirect with Basic Auth preservation!
                    Database = "ods_mfg",
                    Username = "root",
                    Password = "synth_password",
                    Compression = CompressionKind.Zstd,
                    MaxRetries = 2
                },
                Inspection = new InspectionConfig
                {
                    HotWindowDays = 7,
                    AutoHealOnMismatch = true,
                    RefreshMvAfterHeal = true
                },
                Alerts = new AlertConfig
                {
                    Channel = AlertChannelKind.WeCom,
                    WebhookUrl = webhookServer.Url,
                    NotifyOnSyncFailure = true,
                    NotifyOnInspectionMismatch = true
                },
                Tables =
                [
                    new TableSyncConfig
                    {
                        Name = "mes_work_order",
                        SourceName = "mes_synth",
                        SourceSchema = "MES",
                        SourceTable = "WORK_ORDER",
                        TargetTable = "ods_mes_work_order",
                        Columns = ["ORDER_ID", "CREATE_TIME", "UPDATE_TIME", "QTY", "STATUS"],
                        PrimaryKeys = ["ORDER_ID"],
                        PartitionColumn = "CREATE_TIME",
                        UpdateTimeColumn = "UPDATE_TIME",
                        ChecksumNumericColumn = "QTY",
                        ChecksumColumns = ["ORDER_ID", "STATUS"],
                        Parallelism = 4,
                        WriteParallelism = 4,
                        BatchRowCount = 2500,
                        DownstreamMaterializedViews = ["dws_mes_order_wide"]
                    }
                ]
            };

            var table = config.Tables[0];

            // 2. [L1] Multi-reader + multi-writer concurrent full sync of 20,000 rows over real HTTP + Zstd + 307 redirect
            var sw = Stopwatch.StartNew();
            var fullReport = await engine.RunTableSyncAsync(config, table, SyncMode.Full, CancellationToken.None);
            var fullSyncMs = sw.Elapsed.TotalMilliseconds;

            Assert.True(fullReport.Succeeded, fullReport.ErrorMessage);
            Assert.Equal(totalSeedRows, fullReport.RowsRead);
            Assert.Equal(totalSeedRows, fullReport.RowsLoaded);
            Assert.Equal(totalSeedRows, dorisCluster.TotalRows);
            Assert.True(dorisCluster.RedirectCount >= 8); // 20,000 / 2,500 = 8 batches redirected FE -> BE
            Assert.Contains("dws_mes_order_wide", dorisCluster.RefreshedMvs);

            // 3. [L1] Modify a historical row (3 days ago) WITH updated UPDATE_TIME -> incremental sync propagates update
            sw.Restart();
            var histOrderId = await sourceDb.FindFirstOrderIdOnDayAsync(histDay);
            await sourceDb.UpdateOrderAsync(histOrderId, newQty: 999.5m, newStatus: "REWORKED", bumpUpdateTime: true);

            var incReport = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, CancellationToken.None);
            var incMs = sw.Elapsed.TotalMilliseconds;
            Assert.True(incReport.Succeeded, incReport.ErrorMessage);
            Assert.True(incReport.RowsLoaded >= 1);
            Assert.Equal("REWORKED", dorisCluster.GetRow(histOrderId)!.Status);
            Assert.Equal(999.5m, dorisCluster.GetRow(histOrderId)!.Qty);

            // 4. [L3] Oracle MLOG$_ incremental I/U/D deduplication + delete sign + post-commit purge
            sw.Restart();
            var mlogTable = table with
            {
                IncrementalStrategy = IncrementalStrategy.OracleMlog,
                OracleMlogTable = "MLOG$_WORK_ORDER",
                PurgeOracleMlogAfterSync = true,
                DedicatedOracleMlog = true,
                Initialization = InitializationMode.FromSequence,
                InitialSequence = 0
            };
            var mlogTargetId = histOrderId + 1;
            await sourceDb.SimulateMlogUpdateAndDeleteAsync(updateId: histOrderId, deleteId: mlogTargetId);

            var mlogReport = await engine.RunTableSyncAsync(config with { Tables = [mlogTable] }, mlogTable, SyncMode.Incremental, CancellationToken.None);
            var mlogMs = sw.Elapsed.TotalMilliseconds;
            Assert.True(mlogReport.Succeeded, mlogReport.ErrorMessage);
            Assert.Equal("MLOG_UPDATED", dorisCluster.GetRow(histOrderId)!.Status);
            Assert.Null(dorisCluster.GetRow(mlogTargetId)); // Deleted in Doris via __DORIS_DELETE_SIGN__ = 1
            Assert.Equal(0, await sourceDb.CountPendingMlogRowsAsync()); // Purged safely after commit!

            // 5. [L2] Ad-hoc manual SQL tampering (status changed WITHOUT updating UPDATE_TIME + manual SQL DELETE)
            //    Detected via cross-DB MD5 hash checksum & row count, atomically healed via temporary partition swap, and alerted via webhook!
            sw.Restart();
            var tamperDay = today.AddDays(-1);
            var tamperId1 = await sourceDb.FindFirstOrderIdOnDayAsync(tamperDay);
            var tamperId2 = tamperId1 + 1;
            await sourceDb.UpdateOrderAsync(tamperId1, newQty: null, newStatus: "MANUAL_SQL_EDIT", bumpUpdateTime: false);
            await sourceDb.HardDeleteOrderAsync(tamperId2);

            var inspectReport = await engine.RunInspectionAsync(config, table, autoHealOverride: true, CancellationToken.None);
            Assert.True(inspectReport.Succeeded, inspectReport.ErrorMessage);
            Assert.Contains(inspectReport.Mismatches, m => m.PartitionDay == tamperDay);
            Assert.Contains(tamperDay, inspectReport.HealedPartitions);
            Assert.Equal("MANUAL_SQL_EDIT", dorisCluster.GetRow(tamperId1)!.Status);
            Assert.Null(dorisCluster.GetRow(tamperId2)); // Ghost row atomically eradicated by REPLACE PARTITION!
            Assert.NotEmpty(webhookServer.ReceivedPayloads); // WeCom webhook fired!

            // Re-inspect after heal -> 0 mismatches!
            var cleanInspect = await engine.RunInspectionAsync(config, table, autoHealOverride: false, CancellationToken.None);
            var inspectHealMs = sw.Elapsed.TotalMilliseconds;
            Assert.True(cleanInspect.Succeeded);
            Assert.Empty(cleanInspect.Mismatches);

            // 6. [L4] Spin up real ASP.NET Core LetheWake.Host.Web on ephemeral loopback port and verify full ops API
            sw.Restart();
            var webApp = LetheWakeWebApp.Create(
                ["--urls", "http://127.0.0.1:0"],
                config,
                engine,
                stateStore,
                ["Oracle", "MySql"],
                [sourceDb],
                hybridDorisSink,
                webhookNotifier);
            await webApp.StartAsync();
            var webStartMs = sw.Elapsed.TotalMilliseconds;
            try
            {
                sw.Restart();
                var webUrl = webApp.Urls.First();
                using var http = new HttpClient { BaseAddress = new Uri(webUrl) };

                var overview = await http.GetFromJsonAsync<JsonElement>("/api/overview");
                Assert.Equal("synthetic-mes", overview.GetProperty("projectName").GetString());
                Assert.Equal(1, overview.GetProperty("tableCount").GetInt32());
                Assert.True(overview.GetProperty("recentLoadedRows").GetInt64() >= totalSeedRows);
                Assert.True(overview.TryGetProperty("daemon", out _));

                var sanitized = await http.GetStringAsync("/api/config/sanitized");
                Assert.DoesNotContain("synth_password", sanitized, StringComparison.Ordinal);

                var checkResp = await http.PostAsync("/api/check", null);
                checkResp.EnsureSuccessStatusCode();
                var checkJson = await checkResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(checkJson.GetProperty("items").GetArrayLength() >= 2);

                var zhCatalog = await http.GetFromJsonAsync<JsonElement>("/api/i18n/zh-CN");
                Assert.Equal("zh-CN", zhCatalog.GetProperty("language").GetString());
                var enCatalog = await http.GetFromJsonAsync<JsonElement>("/api/i18n/en-US");
                Assert.Equal("en-US", enCatalog.GetProperty("language").GetString());

                var descResp = await http.GetFromJsonAsync<JsonElement>("/api/tables/mes_work_order/describe");
                Assert.Contains("UNIQUE KEY(`ORDER_ID`, `CREATE_TIME`)", descResp.GetProperty("dorisDdl").GetString());

                var previewResp = await http.GetFromJsonAsync<JsonElement>("/api/tables/mes_work_order/preview?limit=5");
                Assert.Equal(5, previewResp.GetProperty("rows").GetArrayLength());

                var healResp = await http.PostAsync($"/api/tables/mes_work_order/heal-partition/{today:yyyy-MM-dd}", null);
                healResp.EnsureSuccessStatusCode();
                var healJson = await healResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(healJson.GetProperty("succeeded").GetBoolean());

                var wdCheck = await http.PostAsync("/api/watchdog/check", null);
                wdCheck.EnsureSuccessStatusCode();

                var testAlert = await http.PostAsync("/api/alerts/test", null);
                testAlert.EnsureSuccessStatusCode();

                // Wide-table steward endpoints: create, preview DDL, deploy, run, query Doris MV status
                var newWide = new WideTableConfig
                {
                    Name = "dws_mes_order_wide",
                    Kind = WideTableKind.AsyncMv,
                    Description = "Synthetic MES wide table",
                    UpstreamTables = ["mes_work_order"],
                    PartitionColumn = "CREATE_DAY",
                    DistributedByColumn = "ORDER_ID",
                    QuerySql = "SELECT date_trunc(CREATE_TIME, 'day') AS CREATE_DAY, ORDER_ID, QTY FROM ods_mfg.ods_mes_work_order"
                };
                var createWideResp = await http.PostAsJsonAsync("/api/wide-tables", newWide);
                createWideResp.EnsureSuccessStatusCode();

                var wideDdlResp = await http.GetFromJsonAsync<JsonElement>("/api/wide-tables/dws_mes_order_wide/ddl");
                Assert.Contains("CREATE MATERIALIZED VIEW IF NOT EXISTS `ods_mfg`.`dws_mes_order_wide`", wideDdlResp.GetProperty("ddl").GetString());

                var deployWideResp = await http.PostAsync("/api/wide-tables/dws_mes_order_wide/deploy", null);
                deployWideResp.EnsureSuccessStatusCode();
                var deployWideJson = await deployWideResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(deployWideJson.GetProperty("succeeded").GetBoolean());

                var runWideResp = await http.PostAsync("/api/wide-tables/dws_mes_order_wide/run", null);
                runWideResp.EnsureSuccessStatusCode();
                var runWideJson = await runWideResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(runWideJson.GetProperty("succeeded").GetBoolean());

                var mvStatusResp = await http.GetFromJsonAsync<JsonElement>("/api/wide-tables/doris-status");
                Assert.True(mvStatusResp.GetProperty("items").GetArrayLength() >= 1);

                var widePreviewResp = await http.GetFromJsonAsync<JsonElement>("/api/wide-tables/dws_mes_order_wide/preview?limit=5");
                Assert.True(widePreviewResp.GetProperty("rows").GetArrayLength() >= 1);

                var history = await http.GetFromJsonAsync<JsonElement>("/api/history/sync?limit=10");
                Assert.True(history.GetArrayLength() >= 3);
                var webCallsMs = sw.Elapsed.TotalMilliseconds;

                var rowsPerSec = totalSeedRows / (fullSyncMs / 1000.0);
                output.WriteLine(
                    $"[TIMING] seed20k={seedMs:F1}ms | fullSync20k={fullSyncMs:F1}ms ({rowsPerSec:N0} rows/s, bytesSent={fullReport.BytesSent:N0}) | incUpdate={incMs:F1}ms | mlogIUD={mlogMs:F1}ms | inspect+heal+reinspect={inspectHealMs:F1}ms | webStartup={webStartMs:F1}ms | webApiCalls={webCallsMs:F1}ms");
            }
            finally
            {
                await webApp.StopAsync();
                await webApp.DisposeAsync();
            }
        }
        finally
        {
            TestDatabase.Release(stateDbPath);
            TestDatabase.Release(sourceDbPath, source: true);
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CredentialResolver_And_WebhookPayloads_WorkCorrectly()
    {
        var envKey = $"LETHEWAKE_TEST_SECRET_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(envKey, "Data Source=test-oracle;");
        try
        {
            var resolved = CredentialResolver.ResolveConnectionString(new SourceConnectionConfig
            {
                ConnectionString = "fallback",
                ConnectionStringEnv = envKey
            });
            Assert.Equal("Data Source=test-oracle;", resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, null);
        }

        var note = new AlertNotification("ERROR", "sync_failed", "Title", "Body", DateTimeOffset.UtcNow);
        Assert.Contains("markdown", WebhookAlertNotifier.BuildPayload(AlertChannelKind.WeCom, note));
        Assert.Contains("text", WebhookAlertNotifier.BuildPayload(AlertChannelKind.DingTalk, note));
        Assert.Contains("msg_type", WebhookAlertNotifier.BuildPayload(AlertChannelKind.Feishu, note));
    }

    [Fact]
    public async Task PipelineThroughput_100kRows_ParallelEncodeAndZstdCompress()
    {
        const int totalRows = 100_000;
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_bench_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new InMemoryBenchmarkSource(totalRows);
            var sink = new CountingDorisSink();
            var engine = new SyncEngineService([source], sink, store);

            var config = new LetheWakeConfig
            {
                ProjectName = "bench",
                StateDbPath = dbPath,
                Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mem"] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
                },
                Doris = new DorisSinkConfig
                {
                    Database = "ods_mfg",
                    Compression = CompressionKind.Zstd
                },
                Tables =
                [
                    new TableSyncConfig
                    {
                        Name = "bench_100k",
                        SourceName = "mem",
                        SourceTable = "BENCH",
                        TargetTable = "ods_bench",
                        PrimaryKeys = ["ORDER_ID"],
                        Columns = ["ORDER_ID", "CREATE_TIME", "UPDATE_TIME", "QTY", "STATUS"],
                        Parallelism = 4,
                        WriteParallelism = 4,
                        BatchRowCount = 25_000,
                        MaxBatchBytes = 32 * 1024 * 1024
                    }
                ]
            };

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            var report = await engine.RunTableSyncAsync(config, config.Tables[0], SyncMode.Full, CancellationToken.None);
            sw.Stop();

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(totalRows, report.RowsRead);
            Assert.Equal(totalRows, report.RowsLoaded);

            var rowsPerSec = totalRows / Math.Max(0.001, sw.Elapsed.TotalSeconds);
            var projected10MSeconds = 10_000_000.0 / rowsPerSec;
            output.WriteLine(
                $"[BENCH_100K] rows={totalRows:N0} | elapsed={sw.Elapsed.TotalMilliseconds:F1}ms | throughput={rowsPerSec:N0} rows/s | compressedBytes={report.BytesSent:N0} | batches={report.BatchesSent} | projected10M={projected10MSeconds:F1}s");
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    private sealed class InMemoryBenchmarkSource(int totalRows) : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;
        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => Task.CompletedTask;
        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult(new TableSchema(null, table.SourceTable, [], "bench-fp"));

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
        {
            var splits = new List<SplitSpec>(table.Parallelism);
            var perSplit = totalRows / table.Parallelism;
            for (var i = 0; i < table.Parallelism; i++)
            {
                var start = i * perSplit + 1;
                var end = i == table.Parallelism - 1 ? totalRows : (i + 1) * perSplit;
                splits.Add(new NumericRangeSplit($"s{i}", "ORDER_ID", start, end));
            }
            return Task.FromResult<IReadOnlyList<SplitSpec>>(splits);
        }

        public async IAsyncEnumerable<RowRecord> ReadSplitAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            var range = (NumericRangeSplit)split;
            var baseDt = new DateTime(2026, 12, 10, 8, 0, 0);
            for (var id = range.StartInclusive; id <= range.EndInclusive; id++)
            {
                var ts = baseDt.AddSeconds(id % 3600);
                yield return new RowRecord([id, ts, ts, 12.5m + (id % 50), (id & 1) == 0 ? "DONE" : "OPEN"]);
            }
            await Task.CompletedTask;
        }

        public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark? watermark, CancellationToken ct) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection, TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark watermark, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class CountingDorisSink : IDorisSink
    {
        public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) => Task.CompletedTask;
        public Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            // Verify payload is valid Zstd by counting compressed bytes; row count matches batch size.
            using var input = new MemoryStream(payload.ToArray());
            using var zstd = new ZstandardStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zstd.CopyTo(output);
            long rows = 0;
            foreach (var b in output.ToArray())
            {
                if (b == DorisRowEncoder.LineDelimiter) rows++;
            }
            return Task.FromResult(new StreamLoadResult(label, "Success", rows, 0, payload.Length, "OK"));
        }
        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string> CreateTemporaryPartitionAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ReplacePartitionWithTemporaryAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay, string temporaryPartitionName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DropTemporaryPartitionIfExistsAsync(DorisSinkConfig sink, TableSyncConfig table, string temporaryPartitionName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task RefreshMaterializedViewsAsync(DorisSinkConfig sink, IReadOnlyList<string> materializedViews, CancellationToken ct) =>
            Task.CompletedTask;
        public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(DorisSinkConfig sink, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>([]);
        public Task ExecuteWideTableCommandAsync(DorisSinkConfig sink, WideTableConfig definition, CancellationToken ct) => Task.CompletedTask;
        public Task DropMaterializedViewIfExistsAsync(DorisSinkConfig sink, string materializedViewName, CancellationToken ct) => Task.CompletedTask;
        public Task<WideTablePreviewResult> PreviewWideTableAsync(DorisSinkConfig sink, string wideTableName, int limit, CancellationToken ct) =>
            Task.FromResult(new WideTablePreviewResult(wideTableName, [], []));
    }

    private sealed record DorisStoredRow(long OrderId, DateTime CreateTime, DateTime UpdateTime, decimal Qty, string Status);

    /// <summary>
    /// Real loopback HTTP server simulating Doris FE (307 Redirect + get_load_state) and BE (Zstd Stream Load).
    /// </summary>
    private sealed class SyntheticDorisCluster : IAsyncDisposable
    {
        private readonly HttpListener _fe = new();
        private readonly HttpListener _be = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<long, DorisStoredRow> _formalRows = new();
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<long, DorisStoredRow>> _tempPartitions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _loadLabels = new(StringComparer.Ordinal);
        private Task? _feLoop;
        private Task? _beLoop;
        private int _redirectCount;

        public string FeUrl { get; private set; } = string.Empty;
        public string BeUrl { get; private set; } = string.Empty;
        public int RedirectCount => _redirectCount;
        public long TotalRows => _formalRows.Count;
        public ConcurrentBag<string> RefreshedMvs { get; } = [];

        public void Start()
        {
            var fePort = AllocateFreePort();
            var bePort = AllocateFreePort();
            FeUrl = $"http://127.0.0.1:{fePort}";
            BeUrl = $"http://127.0.0.1:{bePort}";

            _fe.Prefixes.Add($"{FeUrl}/");
            _be.Prefixes.Add($"{BeUrl}/");
            _fe.Start();
            _be.Start();

            _feLoop = Task.Run(() => ServeFeAsync(_cts.Token));
            _beLoop = Task.Run(() => ServeBeAsync(_cts.Token));
        }

        public DorisStoredRow? GetRow(long orderId) => _formalRows.TryGetValue(orderId, out var row) ? row : null;

        public IReadOnlyList<PartitionFingerprint> ComputeFingerprints(DateOnly fromDay, DateOnly toDay, string? temporary = null)
        {
            return (temporary is null ? _formalRows : _tempPartitions[temporary]).Values
                .Where(r =>
                {
                    var d = DateOnly.FromDateTime(r.CreateTime);
                    return d >= fromDay && d <= toDay;
                })
                .GroupBy(r => DateOnly.FromDateTime(r.CreateTime))
                .OrderBy(g => g.Key)
                .Select(g => new PartitionFingerprint(
                    g.Key,
                    g.LongCount(),
                    g.Sum(x => x.Qty),
                    g.Sum(x => ComputeMd5Prefix32($"{x.OrderId}|{x.Status}"))))
                .ToList();
        }

        public string CreateTemporaryPartition(DateOnly day)
        {
            var name = $"tp_{day:yyyyMMdd}_{Guid.NewGuid():N}"[..24];
            _tempPartitions[name] = new ConcurrentDictionary<long, DorisStoredRow>();
            return name;
        }

        public void ReplacePartition(DateOnly day, string tempName)
        {
            if (!_tempPartitions.TryRemove(tempName, out var tempRows))
            {
                throw new InvalidOperationException($"Temporary partition '{tempName}' not found.");
            }

            // Atomically drop formal rows for that day and insert replacement rows
            foreach (var kv in _formalRows)
            {
                if (DateOnly.FromDateTime(kv.Value.CreateTime) == day)
                {
                    _formalRows.TryRemove(kv.Key, out _);
                }
            }

            foreach (var kv in tempRows)
            {
                _formalRows[kv.Key] = kv.Value;
            }
        }

        public void DropTemporaryPartition(string tempName) => _tempPartitions.TryRemove(tempName, out _);

        private async Task ServeFeAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _fe.GetContextAsync(); }
                catch { break; }

                var path = ctx.Request.Url!.PathAndQuery;
                if (path.Contains("/get_load_state", StringComparison.Ordinal))
                {
                    var label = ctx.Request.QueryString["label"] ?? string.Empty;
                    var state = _loadLabels.GetValueOrDefault(label, "UNKNOWN");
                    await WriteJsonAsync(ctx.Response, 200, new { state });
                    continue;
                }

                // Redirect Stream Load PUT to BE with 307 Temporary Redirect
                Interlocked.Increment(ref _redirectCount);
                ctx.Response.StatusCode = 307;
                ctx.Response.Headers["Location"] = $"{BeUrl}{path}";
                ctx.Response.Close();
            }
        }

        private async Task ServeBeAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _be.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(() => HandleBeRequestAsync(ctx, ct), ct);
            }
        }

        private async Task HandleBeRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            // Verify Basic Auth survived FE -> BE 307 redirect!
            var auth = ctx.Request.Headers["Authorization"];
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Basic ", StringComparison.Ordinal))
            {
                await WriteJsonAsync(ctx.Response, 401, new { Status = "Fail", Message = "Missing Basic Auth" });
                return;
            }

            var label = ctx.Request.Headers["label"] ?? Guid.NewGuid().ToString("N");
            var compressType = ctx.Request.Headers["compress_type"];
            var tempPart = ctx.Request.Headers["temporary_partitions"];

            using var rawBody = new MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(rawBody, ct);
            var bodyBytes = rawBody.ToArray();

            var text = DecompressPayload(bodyBytes, compressType);
            var targetDict = !string.IsNullOrWhiteSpace(tempPart)
                ? _tempPartitions[tempPart]
                : _formalRows;

            long loaded = 0;
            var lines = text.Split('\u0002', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var cols = line.Split('\u0001');
                var orderId = long.Parse(cols[0]);
                var deleteSign = cols[^1];
                if (deleteSign == "1")
                {
                    var originalTime = DateTime.Parse(cols[1]);
                    if (targetDict.TryGetValue(orderId, out var existing) && existing.CreateTime == originalTime)
                    {
                        targetDict.TryRemove(orderId, out _);
                    }
                }
                else
                {
                    var createTime = DateTime.Parse(cols[1]);
                    var updateTime = DateTime.Parse(cols[2]);
                    var qty = decimal.Parse(cols[3]);
                    var status = cols[4];
                    targetDict[orderId] = new DorisStoredRow(orderId, createTime, updateTime, qty, status);
                }

                loaded++;
            }

            _loadLabels[label] = "VISIBLE";
            await WriteJsonAsync(ctx.Response, 200, new
            {
                Label = label,
                Status = "Success",
                NumberLoadedRows = loaded,
                NumberFilteredRows = 0L,
                LoadBytes = (long)bodyBytes.Length,
                Message = "OK"
            });
        }

        private static string DecompressPayload(byte[] bytes, string? compressType)
        {
            if (string.IsNullOrWhiteSpace(compressType))
            {
                return Encoding.UTF8.GetString(bytes);
            }

            using var input = new MemoryStream(bytes);
            using var output = new MemoryStream();
            using Stream decompressor = compressType.ToLowerInvariant() switch
            {
                "zstd" => new ZstandardStream(input, CompressionMode.Decompress),
                "gz" => new GZipStream(input, CompressionMode.Decompress),
                _ => throw new NotSupportedException($"Unsupported compress_type: {compressType}")
            };
            decompressor.CopyTo(output);
            return Encoding.UTF8.GetString(output.ToArray());
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
        {
            response.StatusCode = statusCode;
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
            response.Close();
        }

        private static int AllocateFreePort()
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _fe.Stop();
            _be.Stop();
            _fe.Close();
            _be.Close();
            if (_feLoop is not null) await Task.WhenAny(_feLoop, Task.Delay(500));
            if (_beLoop is not null) await Task.WhenAny(_beLoop, Task.Delay(500));
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Uses the REAL DorisStreamLoadSink for HTTP Stream Load (Zstd + 307 redirect + retries),
    /// while routing SQL metadata operations (partition fingerprints / temp partition swap / MV refresh) to the synthetic cluster.
    /// </summary>
    private sealed class HybridLoopbackDorisSink(DorisStreamLoadSink realHttpSink, SyntheticDorisCluster cluster) : IDorisSink
    {
        public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) => Task.CompletedTask;

        public Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            ReadOnlyMemory<byte> payload,
            string label,
            CompressionKind compression,
            string? temporaryPartitionName,
            CancellationToken ct) =>
            realHttpSink.WriteStreamLoadAsync(sink, table, payload, label, compression, temporaryPartitionName, ct);

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            Task.FromResult(cluster.ComputeFingerprints(fromDay, toDay));

        public Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct) =>
            Task.FromResult(cluster.ComputeFingerprints(day, day, name));

        public Task<string> CreateTemporaryPartitionAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) =>
            Task.FromResult(cluster.CreateTemporaryPartition(partitionDay));

        public Task ReplacePartitionWithTemporaryAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay, string temporaryPartitionName, CancellationToken ct)
        {
            cluster.ReplacePartition(partitionDay, temporaryPartitionName);
            return Task.CompletedTask;
        }

        public Task DropTemporaryPartitionIfExistsAsync(
            DorisSinkConfig sink, TableSyncConfig table, string temporaryPartitionName, CancellationToken ct)
        {
            cluster.DropTemporaryPartition(temporaryPartitionName);
            return Task.CompletedTask;
        }

        public Task RefreshMaterializedViewsAsync(DorisSinkConfig sink, IReadOnlyList<string> materializedViews, CancellationToken ct)
        {
            foreach (var mv in materializedViews)
            {
                cluster.RefreshedMvs.Add(mv);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(DorisSinkConfig sink, CancellationToken ct)
        {
            IReadOnlyList<DorisMaterializedViewStatus> list =
            [
                new DorisMaterializedViewStatus(
                    "dws_mes_order_wide",
                    sink.Database,
                    "NORMAL",
                    true,
                    "AUTO",
                    "SUCCESS",
                    DateTimeOffset.UtcNow.ToString("O"),
                    "0.25s",
                    null)
            ];
            return Task.FromResult(list);
        }

        public Task ExecuteWideTableCommandAsync(DorisSinkConfig sink, WideTableConfig definition, CancellationToken ct) => Task.CompletedTask;

        public Task DropMaterializedViewIfExistsAsync(DorisSinkConfig sink, string materializedViewName, CancellationToken ct) => Task.CompletedTask;

        public Task<WideTablePreviewResult> PreviewWideTableAsync(DorisSinkConfig sink, string wideTableName, int limit, CancellationToken ct) =>
            Task.FromResult(new WideTablePreviewResult(wideTableName, ["CREATE_DAY", "ORDER_ID", "QTY"], [["2026-12-11", 1, 100]]));
    }

    /// <summary>
    /// Real SQLite relational database simulating an Oracle MES database (WORK_ORDER + MLOG$_WORK_ORDER).
    /// </summary>
    private sealed class SyntheticMesDatabase : ISourceAdapter
    {
        private readonly string _connStr;

        public SyntheticMesDatabase(string dbPath)
        {
            _connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        }

        public SourceKind Kind => SourceKind.Oracle;

        public async Task SeedAsync(int totalRows, DateOnly today)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync();
            await using var ddl = new SqliteCommand("""
                CREATE TABLE work_order (
                    ORDER_ID    INTEGER PRIMARY KEY,
                    CREATE_TIME TEXT NOT NULL,
                    UPDATE_TIME TEXT NOT NULL,
                    QTY         REAL NOT NULL,
                    STATUS      TEXT NOT NULL
                );
                CREATE TABLE mlog_work_order (
                    SEQUENCE_NO INTEGER PRIMARY KEY AUTOINCREMENT,
                    ORDER_ID    INTEGER NOT NULL,
                    CREATE_TIME TEXT NULL,
                    DMLTYPE     TEXT NOT NULL
                );
                """, conn);
            await ddl.ExecuteNonQueryAsync();

            await using var tx = await conn.BeginTransactionAsync();
            await using var insert = new SqliteCommand(
                "INSERT INTO work_order (ORDER_ID, CREATE_TIME, UPDATE_TIME, QTY, STATUS) VALUES ($id, $ct, $ut, $qty, $st)",
                conn,
                (SqliteTransaction)tx);

            var pId = insert.Parameters.Add("$id", SqliteType.Integer);
            var pCt = insert.Parameters.Add("$ct", SqliteType.Text);
            var pUt = insert.Parameters.Add("$ut", SqliteType.Text);
            var pQty = insert.Parameters.Add("$qty", SqliteType.Real);
            var pSt = insert.Parameters.Add("$st", SqliteType.Text);

            var baseTime = today.AddDays(-4).ToDateTime(new TimeOnly(0, 0, 0));
            for (var i = 1; i <= totalRows; i++)
            {
                var dayOffset = (i - 1) % 5;
                var ts = baseTime.AddDays(dayOffset).AddSeconds(i % 1800);
                pId.Value = (long)i;
                pCt.Value = ts.ToString("yyyy-MM-dd HH:mm:ss");
                pUt.Value = ts.ToString("yyyy-MM-dd HH:mm:ss");
                pQty.Value = 10.0 + (i % 50);
                pSt.Value = i % 3 == 0 ? "DONE" : "OPEN";
                await insert.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        public async Task<long> FindFirstOrderIdOnDayAsync(DateOnly day)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand(
                "SELECT ORDER_ID FROM work_order WHERE substr(CREATE_TIME, 1, 10) = $d ORDER BY ORDER_ID LIMIT 1", conn);
            cmd.Parameters.AddWithValue("$d", day.ToString("yyyy-MM-dd"));
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        public async Task UpdateOrderAsync(long orderId, decimal? newQty, string newStatus, bool bumpUpdateTime)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync();
            var sql = bumpUpdateTime
                ? "UPDATE work_order SET QTY = COALESCE($qty, QTY), STATUS = $st, UPDATE_TIME = $ut WHERE ORDER_ID = $id"
                : "UPDATE work_order SET QTY = COALESCE($qty, QTY), STATUS = $st WHERE ORDER_ID = $id";
            await using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$id", orderId);
            cmd.Parameters.AddWithValue("$qty", newQty.HasValue ? (double)newQty.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$st", newStatus);
            if (bumpUpdateTime)
            {
                // The synthetic day includes rows as late as 00:29:59. During the
                // first half hour, wall-clock time can precede the full-sync watermark.
                await using var next = new SqliteCommand(
                    "SELECT datetime(MAX(UPDATE_TIME), '+1 minute') FROM work_order", conn);
                cmd.Parameters.AddWithValue("$ut", (string)(await next.ExecuteScalarAsync())!);
            }

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task HardDeleteOrderAsync(long orderId)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand("DELETE FROM work_order WHERE ORDER_ID = $id", conn);
            cmd.Parameters.AddWithValue("$id", orderId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task SimulateMlogUpdateAndDeleteAsync(long updateId, long deleteId)
        {
            await UpdateOrderAsync(updateId, null, "MLOG_UPDATED", bumpUpdateTime: false);

            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand("""
                INSERT INTO mlog_work_order (ORDER_ID, DMLTYPE) VALUES ($u1, 'U');
                INSERT INTO mlog_work_order (ORDER_ID, DMLTYPE) VALUES ($u1, 'U');
                INSERT INTO mlog_work_order (ORDER_ID, DMLTYPE, CREATE_TIME) SELECT ORDER_ID, 'D', CREATE_TIME FROM work_order WHERE ORDER_ID=$d1;
                DELETE FROM work_order WHERE ORDER_ID=$d1;
                """, conn);
            cmd.Parameters.AddWithValue("$u1", updateId);
            cmd.Parameters.AddWithValue("$d1", deleteId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<long> CountPendingMlogRowsAsync()
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync();
            await using var cmd = new SqliteCommand("SELECT COUNT(*) FROM mlog_work_order", conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
        {
            ColumnSchema[] cols =
            [
                new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
                new("CREATE_TIME", CanonicalType.DateTime, "DATE", false),
                new("UPDATE_TIME", CanonicalType.DateTime, "DATE", false),
                new("QTY", CanonicalType.Decimal, "NUMBER", false, 18, 4),
                new("STATUS", CanonicalType.String, "VARCHAR2", false, MaxLength: 32)
            ];
            return Task.FromResult(new TableSchema("MES", "WORK_ORDER", cols, SchemaFingerprint.Compute("MES", "WORK_ORDER", cols)));
        }

        public async Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new SqliteCommand("SELECT MIN(ORDER_ID), MAX(ORDER_ID) FROM work_order", conn);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            var min = r.GetInt64(0);
            var max = r.GetInt64(1);
            var step = (max - min + 1 + table.Parallelism - 1) / table.Parallelism;
            var splits = new List<SplitSpec>();
            for (var s = min; s <= max; s += step)
            {
                splits.Add(new NumericRangeSplit($"pk_{splits.Count}", "ORDER_ID", s, Math.Min(max, s + step - 1)));
            }

            return splits;
        }

        public async IAsyncEnumerable<RowRecord> ReadSplitAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();

            switch (split)
            {
                case NumericRangeSplit nr:
                    cmd.CommandText = "SELECT ORDER_ID, CREATE_TIME, UPDATE_TIME, QTY, STATUS FROM work_order WHERE ORDER_ID >= $a AND ORDER_ID <= $b";
                    cmd.Parameters.AddWithValue("$a", nr.StartInclusive);
                    cmd.Parameters.AddWithValue("$b", nr.EndInclusive);
                    break;
                case PreviewLimitSplit pr:
                    cmd.CommandText = "SELECT ORDER_ID, CREATE_TIME, UPDATE_TIME, QTY, STATUS FROM work_order LIMIT $lim";
                    cmd.Parameters.AddWithValue("$lim", pr.Limit);
                    break;
                case TimeRangeSplit tr:
                    cmd.CommandText = "SELECT ORDER_ID, CREATE_TIME, UPDATE_TIME, QTY, STATUS FROM work_order WHERE CREATE_TIME >= $a AND CREATE_TIME < $b";
                    cmd.Parameters.AddWithValue("$a", tr.StartInclusive.ToString("yyyy-MM-dd HH:mm:ss"));
                    cmd.Parameters.AddWithValue("$b", tr.EndExclusive.ToString("yyyy-MM-dd HH:mm:ss"));
                    break;
                default:
                    cmd.CommandText = "SELECT ORDER_ID, CREATE_TIME, UPDATE_TIME, QTY, STATUS FROM work_order";
                    break;
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var ut = DateTime.Parse(reader.GetString(2));
                yield return new RowRecord(
                    [reader.GetInt64(0), DateTime.Parse(reader.GetString(1)), ut, Convert.ToDecimal(reader.GetDouble(3)), reader.GetString(4)],
                    RowOperation.Upsert,
                    new DateTimeOffset(ut));
            }
        }

        public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync(ct);

            if (table.IncrementalStrategy == IncrementalStrategy.OracleMlog)
            {
                var lastSeq = watermark?.LastSequence ?? 0L;
                await using var cmd = new SqliteCommand("""
                    WITH latest AS (
                        SELECT ORDER_ID, DMLTYPE, SEQUENCE_NO, CREATE_TIME,
                               ROW_NUMBER() OVER (PARTITION BY ORDER_ID ORDER BY SEQUENCE_NO DESC) AS rn
                        FROM mlog_work_order
                        WHERE SEQUENCE_NO > $seq
                    )
                    SELECT COALESCE(w.ORDER_ID, l.ORDER_ID), COALESCE(w.CREATE_TIME, l.CREATE_TIME), w.UPDATE_TIME, w.QTY, w.STATUS, l.DMLTYPE, l.SEQUENCE_NO
                    FROM latest l
                    LEFT JOIN work_order w ON w.ORDER_ID = l.ORDER_ID
                    WHERE l.rn = 1
                    ORDER BY l.SEQUENCE_NO
                    """, conn);
                cmd.Parameters.AddWithValue("$seq", lastSeq);

                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var dml = reader.GetString(5);
                    var seq = reader.GetInt64(6);
                    var op = dml == "D" ? RowOperation.Delete : RowOperation.Upsert;
                    object?[] vals = op == RowOperation.Delete
                        ? [reader.GetInt64(0), DateTime.Parse(reader.GetString(1)), null, null, null]
                        : [reader.GetInt64(0), DateTime.Parse(reader.GetString(1)), DateTime.Parse(reader.GetString(2)), Convert.ToDecimal(reader.GetDouble(3)), reader.GetString(4)];
                    yield return new RowRecord(vals, op, WatermarkSequence: seq);
                }

                yield break;
            }

            var since = watermark?.LastUpdateTime?.LocalDateTime.AddSeconds(-table.LookbackSeconds) ?? DateTime.MinValue;
            await using var utCmd = new SqliteCommand(
                "SELECT ORDER_ID, CREATE_TIME, UPDATE_TIME, QTY, STATUS FROM work_order WHERE UPDATE_TIME >= $s ORDER BY UPDATE_TIME", conn);
            utCmd.Parameters.AddWithValue("$s", since.ToString("yyyy-MM-dd HH:mm:ss"));

            await using var utReader = await utCmd.ExecuteReaderAsync(ct);
            while (await utReader.ReadAsync(ct))
            {
                var ut = DateTime.Parse(utReader.GetString(2));
                yield return new RowRecord(
                    [utReader.GetInt64(0), DateTime.Parse(utReader.GetString(1)), ut, Convert.ToDecimal(utReader.GetDouble(3)), utReader.GetString(4)],
                    RowOperation.Upsert,
                    new DateTimeOffset(ut));
            }
        }

        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) =>
            ReadSplitAsync(
                connection,
                table,
                new TimeRangeSplit($"p_{partitionDay:yyyyMMdd}", "CREATE_TIME", partitionDay.ToDateTime(TimeOnly.MinValue), partitionDay.AddDays(1).ToDateTime(TimeOnly.MinValue)),
                ct);

        public async Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct)
        {
            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new SqliteCommand(
                "SELECT ORDER_ID, CREATE_TIME, QTY, STATUS FROM work_order WHERE CREATE_TIME >= $a AND CREATE_TIME < $b", conn);
            cmd.Parameters.AddWithValue("$a", fromDay.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.Parameters.AddWithValue("$b", toDay.AddDays(1).ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss"));

            var grouped = new Dictionary<DateOnly, (long Count, decimal Sum, long Hash)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                var day = DateOnly.FromDateTime(DateTime.Parse(reader.GetString(1)));
                var qty = Convert.ToDecimal(reader.GetDouble(2));
                var status = reader.GetString(3);
                var h = ComputeMd5Prefix32($"{id}|{status}");

                if (grouped.TryGetValue(day, out var cur))
                {
                    grouped[day] = (cur.Count + 1, cur.Sum + qty, cur.Hash + h);
                }
                else
                {
                    grouped[day] = (1, qty, h);
                }
            }

            return grouped.OrderBy(kv => kv.Key)
                .Select(kv => new PartitionFingerprint(kv.Key, kv.Value.Count, kv.Value.Sum, kv.Value.Hash))
                .ToList();
        }

        public async Task AcknowledgeWatermarkAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark watermark, CancellationToken ct)
        {
            if (table.IncrementalStrategy != IncrementalStrategy.OracleMlog || !table.PurgeOracleMlogAfterSync || !watermark.LastSequence.HasValue)
            {
                return;
            }

            await using var conn = new SqliteConnection(_connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new SqliteCommand("DELETE FROM mlog_work_order WHERE SEQUENCE_NO <= $seq", conn);
            cmd.Parameters.AddWithValue("$seq", watermark.LastSequence.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private sealed class SyntheticWebhookServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        public string Url { get; private set; } = string.Empty;
        public ConcurrentBag<string> ReceivedPayloads { get; } = [];

        public void Start()
        {
            using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            Url = $"http://127.0.0.1:{port}/webhook";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; }

                    using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    ReceivedPayloads.Add(await sr.ReadToEndAsync());
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Close();
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            _listener.Close();
            if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(500));
            _cts.Dispose();
        }
    }

    private static long ComputeMd5Prefix32(string input)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return ((long)hash[0] << 24) | ((long)hash[1] << 16) | ((long)hash[2] << 8) | hash[3];
    }
}
