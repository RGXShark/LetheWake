using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

// W2-08 independent blind acceptance for main line S, using the private inputs frozen in
// evidence/08/blind-inputs.private.md (project bw2_s_blind_9c41, table WO_ROUTING_9C41,
// target ods_wo_routing_9c41, BatchRowCount=7). These tests are not disclosed to the
// implementation workers before the acceptance run.
public sealed class W208BlindSyncAcceptanceTests
{
    private static string NewDb() => Path.Combine(Path.GetTempPath(), $"lw_w208s_{Guid.NewGuid():N}.db");

    private static LetheWakeConfig BlindConfig(string db, string endpoint)
    {
        var table = new TableSyncConfig
        {
            Name = "wo_routing_blind_9c41",
            PipelineId = "wo_routing_blind_9c41",
            Initialization = InitializationMode.RequireFull,
            SourceName = "mes_blind_9c41",
            SourceTable = "WO_ROUTING_9C41",
            TargetTable = "ods_wo_routing_9c41",
            Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
            PrimaryKeys = ["ORDER_ID"],
            UpdateTimeColumn = "UPDATE_TIME",
            Parallelism = 1,
            WriteParallelism = 1,
            BatchRowCount = 7,
            MaxBatchBytes = 16 * 1024 * 1024,
            LookbackSeconds = 120,
            DownstreamMaterializedViews = []
        };
        return new LetheWakeConfig
        {
            ProjectName = "bw2_s_blind_9c41",
            StateDbPath = db,
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_blind_9c41"] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
            },
            Doris = new DorisSinkConfig
            {
                FeHttpEndpoints = endpoint,
                QueryHost = "127.0.0.1",
                QueryPort = 9030,
                Database = "ods_mfg",
                Username = W1BTestSupport.Username,
                Password = W1BTestSupport.Password,
                Compression = CompressionKind.None,
                MaxRetries = 0,
                HttpTimeoutSeconds = 5
            },
            Tables = [table]
        };
    }

    private static IReadOnlyDictionary<string, string?>[] ReadyDescribeRows() =>
    [
        W1BTestSupport.Row(("Field", "ORDER_ID"), ("Type", "BIGINT"), ("Null", "NO"), ("Key", "PRI")),
        W1BTestSupport.Row(("Field", "QTY"), ("Type", "DECIMAL(18,4)"), ("Null", "YES"), ("Key", "")),
        W1BTestSupport.Row(("Field", "CREATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "NO"), ("Key", "")),
        W1BTestSupport.Row(("Field", "UPDATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "YES"), ("Key", ""))
    ];

    private static IReadOnlyDictionary<string, string?>[] NarrowDescribeRows() =>
    [
        W1BTestSupport.Row(("Field", "ORDER_ID"), ("Type", "INT"), ("Null", "NO"), ("Key", "PRI")),
        W1BTestSupport.Row(("Field", "QTY"), ("Type", "DECIMAL(18,4)"), ("Null", "YES"), ("Key", "")),
        W1BTestSupport.Row(("Field", "CREATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "NO"), ("Key", "")),
        W1BTestSupport.Row(("Field", "UPDATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "YES"), ("Key", ""))
    ];

    private static DorisSqlQueryResult TableMissing() => new()
    {
        Failure = DorisSqlFailureKind.TableMissing,
        ErrorCode = "sql_table_missing",
        MySqlErrorNumber = 1146
    };

    private static W1BLoopbackDorisServer SuccessServer() => new(request =>
    {
        var label = request.Header("label") ?? string.Empty;
        var rows = request.Body.Count(b => b == DorisRowEncoder.LineDelimiter);
        return W1BResponse.FromJson(200,
            $"{{\"Label\":\"{label}\",\"Status\":\"Success\",\"NumberLoadedRows\":{rows}," +
            $"\"NumberFilteredRows\":0,\"NumberTotalRows\":{rows}}}");
    });

    private static int PutCount(W1BLoopbackDorisServer server) =>
        server.Requests.Count(request => request.Method == "PUT");

    private sealed class BlindSource : FakeSourceAdapter
    {
        private int _businessRows;
        public int BusinessRows => Volatile.Read(ref _businessRows);

        public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SplitSpec split,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var row in base.ReadSplitAsync(connection, table, split, ct))
            {
                Interlocked.Increment(ref _businessRows);
                yield return row;
            }
        }
    }

    [Fact]
    public async Task W208_S_Blind_MissingTarget_BlocksZeroReadZeroPut_ThenReadyFullAndIncrementalSucceed()
    {
        var db = NewDb();
        var sql = new W1BFakeSqlExecutor { Handler = _ => TableMissing() };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var config = BlindConfig(db, server.BaseUrl);
            var table = config.Tables.Single();
            var store = new SqliteStateStore(db);
            var source = new BlindSource();
            var engine = new SyncEngineService([source], sink, store);

            foreach (var mode in new[] { SyncMode.Full, SyncMode.Incremental })
            {
                var blocked = await engine.RunTableSyncAsync(config, table, mode, default);
                Assert.False(blocked.Succeeded);
                Assert.Equal("target_table_missing", blocked.ErrorMessage);
                Assert.Equal(0, blocked.RowsRead);
                Assert.Equal(0, blocked.RowsLoaded);
                Assert.Equal(0, source.BusinessRows);
                Assert.Equal(0, PutCount(server));
                Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
            }

            // The target becomes ready (same pipeline/config then succeeds end to end).
            sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                ? new DorisSqlQueryResult { Rows = ReadyDescribeRows() }
                : new DorisSqlQueryResult();

            var full = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
            Assert.True(full.Succeeded, full.ErrorMessage);
            Assert.Equal(5, full.RowsRead);
            Assert.Equal(5, full.RowsLoaded);
            Assert.True(source.BusinessRows >= 5);
            Assert.True(PutCount(server) > 0);
            var watermark = await store.GetWatermarkAsync(config.ProjectName, table.Name, default);
            Assert.NotNull(watermark);

            var incremental = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.True(incremental.Succeeded, incremental.ErrorMessage);
            Assert.Equal(2, incremental.RowsRead);
            Assert.True(source.AckCount == 1);
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Fact]
    public async Task W208_S_Blind_TargetPermissionDenied_BlocksBothModes_ZeroReadZeroPut()
    {
        var db = NewDb();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.PermissionDenied,
                ErrorCode = "sql_permission_denied",
                MySqlErrorNumber = 1142
            }
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var config = BlindConfig(db, server.BaseUrl);
            var table = config.Tables.Single();
            var store = new SqliteStateStore(db);
            var source = new BlindSource();
            var engine = new SyncEngineService([source], sink, store);

            foreach (var mode in new[] { SyncMode.Full, SyncMode.Incremental })
            {
                var report = await engine.RunTableSyncAsync(config, table, mode, default);
                Assert.False(report.Succeeded);
                Assert.Equal("target_permission_denied", report.ErrorMessage);
                Assert.Equal(0, report.RowsRead);
                Assert.Equal(0, source.BusinessRows);
                Assert.Equal(0, PutCount(server));
                Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
            }
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Fact]
    public async Task W208_S_Blind_TargetColumnCapacityInsufficient_BlocksBothModes_ZeroReadZeroPut()
    {
        var db = NewDb();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                ? new DorisSqlQueryResult { Rows = NarrowDescribeRows() }
                : new DorisSqlQueryResult()
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var config = BlindConfig(db, server.BaseUrl);
            var table = config.Tables.Single();
            var store = new SqliteStateStore(db);
            var source = new BlindSource();
            var engine = new SyncEngineService([source], sink, store);

            foreach (var mode in new[] { SyncMode.Full, SyncMode.Incremental })
            {
                var report = await engine.RunTableSyncAsync(config, table, mode, default);
                Assert.False(report.Succeeded);
                Assert.Equal("target_column_capacity_insufficient", report.ErrorMessage);
                Assert.Equal(0, report.RowsRead);
                Assert.Equal(0, source.BusinessRows);
                Assert.Equal(0, PutCount(server));
                Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
            }
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Fact]
    public async Task W208_S_Blind_Toctou_PreflightReadyThenTargetNarrow_ExecutionRechecksBeforeRead()
    {
        var db = NewDb();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                ? new DorisSqlQueryResult { Rows = ReadyDescribeRows() }
                : new DorisSqlQueryResult()
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var config = BlindConfig(db, server.BaseUrl);
            var table = config.Tables.Single();
            var store = new SqliteStateStore(db);
            var source = new BlindSource();
            var engine = new SyncEngineService([source], sink, store);

            var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
            Assert.False(preflight.IsBlocked);
            Assert.Equal(0, source.BusinessRows);
            Assert.Equal(0, PutCount(server));

            // Target becomes narrower after the read-only preflight passed.
            sql.Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                ? new DorisSqlQueryResult { Rows = NarrowDescribeRows() }
                : new DorisSqlQueryResult();

            var run = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
            Assert.False(run.Succeeded);
            Assert.Equal("target_column_capacity_insufficient", run.ErrorMessage);
            Assert.Equal(0, run.RowsRead);
            Assert.Equal(0, source.BusinessRows);
            Assert.Equal(0, PutCount(server));
            Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
            Assert.Equal(2, sql.Statements.Count(s => s.Sql.StartsWith("DESC ", StringComparison.Ordinal)));
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Fact]
    public async Task W208_S_Blind_LegacyProbeLessTarget_PreflightNotCheckedButFullRunStillSucceeds()
    {
        var db = NewDb();
        using var server = SuccessServer();
        try
        {
            var config = BlindConfig(db, server.BaseUrl);
            var table = config.Tables.Single();
            var store = new SqliteStateStore(db);
            var source = new BlindSource();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);

            var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
            Assert.False(preflight.IsBlocked);
            Assert.Contains(preflight.Checks, c => c.Code == "target_probe_not_supported" &&
                c.Status == PreflightCheckStatus.NotChecked && !c.BlocksOperation);

            var run = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
            Assert.True(run.Succeeded, run.ErrorMessage);
            Assert.Equal(5, run.RowsLoaded);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.NotNull(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }
}
