using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 private blind inputs for W2-S2: private project fx8k_blind_9e14, table manifest_head_fx8k,
/// target ods_manifest_head_fx8k, expected physical key (HEAD_ID, CREATE_DAY). Both the actual
/// Doris probe and the real SyncEngineService sync/repair entries are exercised with zero
/// business reads and zero writes on every key-mismatch variant.
/// </summary>
public sealed class W2Fix01P08PhysicalKeyBlindTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-fx8k9e14-");

    private string Db => Path.Combine(_directory.FullName, "state.db");
    private static DateOnly Today => W2Fix01P08Fixtures.Today;

    public void Dispose()
    {
        TestDatabase.Release(Db);
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static LetheWakeConfig KeyConfig(string db, string variant = "ready")
    {
        var baseline = CreateConfig(db);
        var table = baseline.Tables.Single() with
        {
            Name = "manifest_head_fx8k",
            PipelineId = "manifest_head_fx8k-pipe-9e14",
            SourceName = "mes_fx8k",
            SourceSchema = "FX8K_MES",
            SourceTable = "MANIFEST_HEAD_FX8K",
            TargetTable = "ods_manifest_head_fx8k",
            Columns = ["HEAD_ID", "TENANT_ID", "PIECE_QTY", "CREATE_DAY", "TOUCH_TS"],
            PrimaryKeys = variant == "order" ? ["CREATE_DAY", "HEAD_ID"] : ["HEAD_ID"],
            PartitionColumn = "CREATE_DAY",
            UpdateTimeColumn = "TOUCH_TS",
            Parallelism = 2,
            BatchRowCount = 2,
            DownstreamMaterializedViews = []
        };
        return baseline with
        {
            ProjectName = W2Fix01P08Fixtures.KProject,
            Doris = baseline.Doris with { Database = "ods_fx8k" },
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_fx8k"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, InstanceId = "fx8k-ora" }
            },
            Tables = [table],
            Inspection = baseline.Inspection with { HotWindowDays = 1 }
        };
    }

    private static TableSyncConfig TableFor(string db, string variant) =>
        KeyConfig(db, variant).Tables.Single();

    private static string ExpectedCode(string variant) => variant switch
    {
        "nokey" => "target_key_evidence_unavailable",
        "ready" => "target_ready",
        _ => "target_key_order_mismatch"
    };

    private static TargetReadinessState ExpectedState(string variant) => variant switch
    {
        "nokey" => TargetReadinessState.MetadataUnavailable,
        "ready" => TargetReadinessState.Ready,
        _ => TargetReadinessState.SchemaMismatch
    };

    private static IReadOnlyDictionary<string, string?> Row(string name, string type, string nullable, string key) =>
        W1BTestSupport.Row(("Field", name), ("Type", type), ("Null", nullable), ("Key", key));

    private static IReadOnlyDictionary<string, string?>[] DescRows(string variant)
    {
        var tenantKey = variant == "extra" ? "UNI" : "false";
        var headKey = variant == "nokey" ? "false" : "UNI";
        var dayKey = variant == "nokey" ? "false" : "UNI";
        return
        [
            Row("HEAD_ID", "bigint", "No", headKey),
            Row("TENANT_ID", "int", "No", tenantKey),
            Row("PIECE_QTY", "decimal(18,4)", "Yes", "false"),
            Row("CREATE_DAY", "datetime(6)", "No", dayKey),
            Row("TOUCH_TS", "datetime(6)", "Yes", "false")
        ];
    }

    private const string CreateTableSql =
        "CREATE TABLE `ods_fx8k`.`manifest_head_fx8k` (`HEAD_ID` bigint NOT NULL, `TENANT_ID` int NOT NULL, " +
        "`PIECE_QTY` decimal(18,4) NULL, `CREATE_DAY` datetime(6) NOT NULL, `TOUCH_TS` datetime(6) NULL) ENGINE=OLAP " +
        "UNIQUE KEY(`HEAD_ID`, `CREATE_DAY`) AUTO PARTITION BY RANGE (date_trunc(`CREATE_DAY`, 'day')) () " +
        "DISTRIBUTED BY HASH(`HEAD_ID`) BUCKETS 1";

    private static W1BFakeSqlExecutor KeySql(string variant) => new()
    {
        Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? new DorisSqlQueryResult { Rows = DescRows(variant) }
            : new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(("Table", "manifest_head_fx8k"), ("Create Table", CreateTableSql))
                ]
            }
    };

    private static DorisSinkConfig ProbeSinkConfig() =>
        W1BTestSupport.Sink("http://127.0.0.1:65531") with { Database = "ods_fx8k" };

    // ----- real Doris probe with private columns -----------------------------------------------

    [Theory]
    [InlineData("ready")]
    [InlineData("extra")]
    [InlineData("nokey")]
    [InlineData("order")]
    public async Task RealDorisProbe_PrivatePhysicalKeyVariants(string variant)
    {
        var db = Db;
        var config = KeyConfig(db, variant);
        var table = config.Tables.Single();
        var schema = KeySource.SchemaFor(table);
        var expectedKey = string.Join(",", TargetKey.Resolve(table, schema));
        if (variant == "order")
        {
            Assert.Equal("CREATE_DAY,HEAD_ID", expectedKey);
        }
        else
        {
            Assert.Equal("HEAD_ID,CREATE_DAY", expectedKey);
        }

        using var handler = new CountingHttpHandler();
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http, sqlQuery: KeySql(variant));

        var facts = await sink.ProbeTargetReadinessAsync(ProbeSinkConfig(), table, schema, default);

        Assert.Equal(ExpectedState(variant), facts.State);
        Assert.Equal(ExpectedCode(variant), facts.Code);
        Assert.Equal(0, handler.Requests); // metadata probe never issues a Stream Load PUT
        if (variant == "ready")
        {
            Assert.Empty(facts.SchemaMismatches);
        }
        else if (variant == "nokey")
        {
            Assert.Empty(facts.SchemaMismatches);
        }
        else
        {
            Assert.NotEmpty(facts.SchemaMismatches);
        }
    }

    // ----- real SyncEngineService sync entry: mismatch blocks before business read / PUT ---------

    [Theory]
    [InlineData("extra")]
    [InlineData("nokey")]
    [InlineData("order")]
    public async Task RealSyncEntry_PhysicalKeyMismatch_ZeroBusinessReadsZeroPuts(string variant)
    {
        var config = KeyConfig(Db, variant);
        var table = config.Tables.Single();
        var source = new KeySource();
        using var handler = new CountingHttpHandler();
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http, sqlQuery: KeySql(variant));
        var store = new SqliteStateStore(Db);
        var identity = TablePlan.Create(config, table).Identity;
        var engine = new SyncEngineService([source], sink, store);

        var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
        Assert.True(preflight.IsBlocked);
        Assert.Equal(ExpectedCode(variant), preflight.PrimaryBlockerCode);

        foreach (var mode in new[] { SyncMode.Full, SyncMode.Incremental })
        {
            var report = await engine.RunTableSyncAsync(config, table, mode, default);
            Assert.False(report.Succeeded);
            Assert.Contains(ExpectedCode(variant), report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(0, report.RowsRead);
            Assert.Equal(0, report.RowsLoaded);
            Assert.Equal(0, source.BusinessRows);
            Assert.Equal(0, handler.Requests);
            Assert.Null(await store.GetCheckpointAsync(identity, default));
        }
    }

    // ----- real SyncEngineService repair entry: mismatch blocks zero partition reads / writes ----

    [Theory]
    [InlineData("extra", true)]
    [InlineData("extra", false)]
    [InlineData("nokey", true)]
    [InlineData("nokey", false)]
    [InlineData("order", true)]
    [InlineData("order", false)]
    public async Task RealRepairEntry_PhysicalKeyMismatch_ZeroPartitionReadsAndWrites(string variant, bool manual)
    {
        var config = KeyConfig(Db, variant);
        var table = config.Tables.Single();
        var source = new KeySource();
        var sink = new W2Fix01P08GateTarget
        {
            FactsOverride = new TargetReadinessFacts
            {
                State = ExpectedState(variant),
                Code = ExpectedCode(variant),
                WritePrivilegeVerified = variant == "nokey" ? null : true,
                SchemaMismatches = variant == "nokey"
                    ? []
                    : [new TargetSchemaMismatchFact("TENANT_ID", ExpectedCode(variant), "HEAD_ID,CREATE_DAY", "HEAD_ID,TENANT_ID,CREATE_DAY")]
            }
        };
        var store = new SqliteStateStore(Db);
        var identity = TablePlan.Create(config, table).Identity;
        var engine = new SyncEngineService([source], sink, store);

        if (manual)
        {
            var report = await engine.RebuildPartitionAsync(config, table, Today, default);
            Assert.False(report.Succeeded);
            Assert.Contains(ExpectedCode(variant), report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(0, report.RowsRead);
            Assert.Equal(0, report.RowsLoaded);
        }
        else
        {
            var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
            Assert.False(report.Succeeded);
            Assert.Contains(ExpectedCode(variant), report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Empty(report.HealedPartitions);
        }

        Assert.True(sink.Probes >= 1);
        Assert.Equal(0, source.PartitionReads);
        Assert.Equal(0, source.BusinessRows);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
    }

    // ----- private source fixture (identical schema to the frozen blind design) -------------------

    private sealed class KeySource : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;
        public int BusinessRows { get; private set; }
        public int PartitionReads { get; private set; }
        public int IncrementalReads { get; private set; }

        private static readonly ColumnSchema[] s_columns =
        [
            new("HEAD_ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
            new("TENANT_ID", CanonicalType.Int32, "NUMBER", false),
            new("PIECE_QTY", CanonicalType.Decimal, "NUMBER", true, 18, 4),
            new("CREATE_DAY", CanonicalType.DateTime, "DATE", false),
            new("TOUCH_TS", CanonicalType.DateTime, "DATE", true)
        ];

        public static TableSchema SchemaFor(TableSyncConfig table) =>
            new(table.SourceSchema, table.SourceTable, s_columns, "fx8k9e14-source-fingerprint");

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct) => Task.FromResult(SchemaFor(table));

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SplitSpec>>([new FullScanSplit("fx8k-s0")]);

        public async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            for (var i = 0; i < 5; i++)
            {
                BusinessRows++;
                yield return Row(100L + i, Today);
            }
        }

        public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            IncrementalReads++;
            yield return Row(200L, Today);
        }

        public async IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly partitionDay, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            for (var i = 0; i < 100; i++)
            {
                PartitionReads++;
                yield return Row(300L + i, partitionDay);
            }
        }

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>([new PartitionFingerprint(toDay, 100, 1000m)]);

        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct) => Task.CompletedTask;

        private static RowRecord Row(long id, DateOnly day)
        {
            var date = day.ToDateTime(TimeOnly.MinValue);
            var touched = day.ToDateTime(new TimeOnly(10, 0));
            return new RowRecord([id, 10, 12.5m, date, touched], RowOperation.Upsert, touched);
        }
    }

    private sealed class CountingHttpHandler : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });
        }
    }
}
