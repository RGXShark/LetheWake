using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2-05: real SyncEngineService + real DorisStreamLoadSink (read-only SQL seam and loopback HTTP)
/// proofs for the unified pre-sync gate. Each test owns a unique temporary SQLite file; no test
/// contacts a real source/target database. These tests are authored statically for 08 to execute.
/// </summary>
public sealed class W205SyncPreflightGateTests : IDisposable
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const long ExpectedRows = 5;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w205-");
    private readonly List<string> _databases = [];

    private string NewDb()
    {
        var path = Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N") + ".db");
        _databases.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var database in _databases)
        {
            TestDatabase.Release(database);
        }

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

    // ---------------------------------------------------------------------------------------------
    // Missing target: blocks both modes before any business source read / PUT / watermark / refresh.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_MissingTarget_BlocksFullAndIncremental_ThenRepairedTargetPassesBothModes()
    {
        var db = NewDb();
        var sql = new W205SqlExecutor
        {
            Handler = _ => DescribeFailure(DorisSqlFailureKind.TableMissing, 1146)
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var inner = new DorisStreamLoadSink(http, null, sql);
        var sink = new ObservedDorisSink(inner);
        var source = new CountingSource();
        var config = Config(db, server.BaseUrl, W205Table());
        var table = config.Tables.Single();
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var full = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.False(full.Succeeded);
        Assert.Equal("target_table_missing", full.ErrorMessage);
        Assert.Equal(0, full.RowsRead);
        Assert.Equal(0, full.RowsLoaded);
        Assert.Equal(0, full.BatchesSent);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, source.AckCount);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));

        var incremental = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        Assert.False(incremental.Succeeded);
        Assert.Equal("target_table_missing", incremental.ErrorMessage);
        Assert.Equal(0, incremental.RowsRead);
        Assert.Equal(0, incremental.RowsLoaded);
        Assert.Equal(0, incremental.BatchesSent);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, source.AckCount);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
        // Source Describe (read-only metadata) is separate from zero business reads; one DESC per
        // blocked run is the real target readiness probe.
        Assert.Equal(2, source.DescribeCount);
        Assert.Equal(0, source.FullReads + source.IncrementalReads);
        Assert.Equal(2, sql.Statements.Count(statement =>
            statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)));
        Assert.Equal(2, sink.ProbeCalls);

        // Repair the target metadata: the same pipeline now passes full and incremental end to end.
        sql.Handler = statement =>
            statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                ? new DorisSqlQueryResult { Rows = ReadyDescribeRows() }
                : new DorisSqlQueryResult();

        var repairedFull = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.True(repairedFull.Succeeded, repairedFull.ErrorMessage);
        Assert.Equal(5, repairedFull.RowsLoaded);
        Assert.True(source.FullReads > 0);
        Assert.True(PutCount(server) > 0);
        Assert.True(sink.Refreshes >= 1);
        Assert.NotNull(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));

        var repairedIncremental = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        Assert.True(repairedIncremental.Succeeded, repairedIncremental.ErrorMessage);
        Assert.Equal(2, repairedIncremental.RowsRead);
        Assert.True(source.IncrementalReads > 0);
        Assert.Equal(99L, (await store.GetWatermarkAsync(config.ProjectName, table.Name, default))!.LastSequence);
        Assert.True(sink.Refreshes >= 2);
    }

    // ---------------------------------------------------------------------------------------------
    // Permission and capacity failures must be blocked before business reads and PUTs.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_TargetPermissionDenied_BlocksBeforeAnyBusinessReadPutWatermarkOrRefresh()
    {
        var db = NewDb();
        var sql = new W205SqlExecutor
        {
            Handler = _ => DescribeFailure(DorisSqlFailureKind.PermissionDenied, 1142)
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var inner = new DorisStreamLoadSink(http, null, sql);
        var sink = new ObservedDorisSink(inner);
        var source = new CountingSource();
        var config = Config(db, server.BaseUrl, W205Table());
        var table = config.Tables.Single();
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
        Assert.True(preflight.IsBlocked);
        Assert.Equal("target_permission_denied", preflight.PrimaryBlockerCode);
        Assert.Equal(0, source.FullReads + source.IncrementalReads);
        Assert.Equal(0, PutCount(server));

        var full = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.False(full.Succeeded);
        Assert.Equal("target_permission_denied", full.ErrorMessage);
        Assert.Equal(0, full.RowsRead);
        Assert.Equal(0, full.RowsLoaded);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));

        var incremental = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        Assert.False(incremental.Succeeded);
        Assert.Equal("target_permission_denied", incremental.ErrorMessage);
        Assert.Equal(0, incremental.RowsRead);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
    }

    [Fact]
    public async Task W205_TargetColumnCapacityInsufficient_BlocksBeforeAnyBusinessReadPutWatermarkOrRefresh()
    {
        var db = NewDb();
        var sql = new W205SqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult { Rows = NarrowDescribeRows() }
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var inner = new DorisStreamLoadSink(http, null, sql);
        var sink = new ObservedDorisSink(inner);
        var source = new CountingSource();
        var config = Config(db, server.BaseUrl, W205Table());
        var table = config.Tables.Single();
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
        Assert.True(preflight.IsBlocked);
        Assert.Equal("target_column_capacity_insufficient", preflight.PrimaryBlockerCode);
        Assert.Equal(0, source.FullReads + source.IncrementalReads);

        var full = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.False(full.Succeeded);
        Assert.Equal("target_column_capacity_insufficient", full.ErrorMessage);
        Assert.Equal(0, full.RowsRead);
        Assert.Equal(0, full.RowsLoaded);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));

        var incremental = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        Assert.False(incremental.Succeeded);
        Assert.Equal("target_column_capacity_insufficient", incremental.ErrorMessage);
        Assert.Equal(0, incremental.RowsRead);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // Independent findings are additive: three unresolved numeric columns + missing target.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_Preflight_KeepsAllThreeUnresolvedNumericColumns_AndMissingTarget_Together()
    {
        var db = NewDb();
        var sql = new W205SqlExecutor
        {
            Handler = _ => DescribeFailure(DorisSqlFailureKind.TableMissing, 1146)
        };
        using var sink = new DorisStreamLoadSink(null, null, sql);
        var source = new ThreeNumericSource();
        var table = new TableSyncConfig
        {
            Name = "numeric_table",
            PipelineId = "numeric_table",
            Initialization = InitializationMode.RequireFull,
            SourceName = "mes_oracle",
            SourceTable = "WORK_NUMERIC",
            TargetTable = "ods_numeric_table",
            Columns = ["ID", "AMOUNT", "TAX_AMOUNT", "DISCOUNT_AMOUNT"],
            PrimaryKeys = ["ID"],
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_NUMERIC",
            DedicatedOracleMlog = true,
            InitialSequence = 9000,
            Parallelism = 1,
            WriteParallelism = 1,
            BatchRowCount = 5,
            MaxBatchBytes = 16 * 1024 * 1024
        };
        var config = Config(db, "http://127.0.0.1:1", table);
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var report = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);

        Assert.True(report.IsBlocked);
        Assert.Equal("target_table_missing", report.PrimaryBlockerCode);
        Assert.Equal(2, report.Checks.Count);
        var target = Assert.Single(report.Checks, check => check.Code == "target_table_missing");
        Assert.True(target.BlocksOperation);
        var numeric = Assert.Single(report.Checks, check => check.Code == "source_numeric_mapping_unresolved");
        Assert.True(numeric.BlocksOperation);
        Assert.Equal("mapping", numeric.Category);
        Assert.Equal(
            new[] { "AMOUNT", "TAX_AMOUNT", "DISCOUNT_AMOUNT" },
            numeric.AffectedColumns.ToArray());
        Assert.Equal(1, source.ProbeCount);
        Assert.Equal(1, source.DescribeCount);
        Assert.Equal(0, source.BusinessReads);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // TOCTOU: a clean preflight never authorizes the run; the lease-held execution rechecks.
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("missing")]
    [InlineData("narrow")]
    public async Task W205_Toctou_PreflightPassesThenTargetChanges_ExecutionRechecksInsideLease(string mutation)
    {
        var db = NewDb();
        var sql = new W205SqlExecutor
        {
            Handler = statement =>
                statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
                    ? new DorisSqlQueryResult { Rows = ReadyDescribeRows() }
                    : new DorisSqlQueryResult()
        };
        using var server = SuccessServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var inner = new DorisStreamLoadSink(http, null, sql);
        var sink = new ObservedDorisSink(inner);
        var source = new CountingSource();
        var config = Config(db, server.BaseUrl, W205Table());
        var table = config.Tables.Single();
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
        Assert.False(preflight.IsBlocked);
        Assert.Contains(preflight.Checks, check => check.Code == "target_ready");
        Assert.DoesNotContain(preflight.Checks, check => check.BlocksOperation);
        Assert.Equal(0, source.FullReads + source.IncrementalReads);
        Assert.Equal(0, PutCount(server));

        // The target changes after the read-only preflight succeeded but before the run takes its lease.
        if (mutation == "missing")
        {
            sql.Handler = _ => DescribeFailure(DorisSqlFailureKind.TableMissing, 1146);
        }
        else
        {
            sql.Handler = _ => new DorisSqlQueryResult { Rows = NarrowDescribeRows() };
        }

        var run = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);

        Assert.False(run.Succeeded);
        Assert.Equal(
            mutation == "missing" ? "target_table_missing" : "target_column_capacity_insufficient",
            run.ErrorMessage);
        Assert.Equal(0, run.RowsRead);
        Assert.Equal(0, run.RowsLoaded);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, PutCount(server));
        Assert.Equal(0, sink.Refreshes);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
        // The preflight probe plus the execution-point probe both ran as read-only metadata SQL.
        Assert.Equal(2, sql.Statements.Count(statement =>
            statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)));
    }

    // ---------------------------------------------------------------------------------------------
    // F3: a VISIBLE missing-count batch and an UNKNOWN batch block write, but not read-only verify.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_VisibleMissingAndUnknownBatches_BlockAdvanceWithoutResend_RecoveryVerifyStillAllowed()
    {
        var db = NewDb();
        var config = Config(db, "http://127.0.0.1:1", W205Table());
        var table = config.Tables.Single();
        var binding = ExecutionBindingFactory.Bind(config, table);
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);
        const string unknownLabel = "lw_w205_unknown";
        const string visibleLabel = "lw_w205_visible_missing";
        await store.RecordBatchAsync(binding.Identity, Batch(unknownLabel), default);
        await CommitEvidenceAsync(store, binding, Batch(visibleLabel), "VISIBLE", rows: null, "w205-visible-missing");

        var source = new CountingSource();
        var sink = new SyncEngineServiceTests.FakeDorisSink();
        var engine = new SyncEngineService([source], sink, store);

        var verify = await engine.PreflightAsync(config, table, PreflightOperation.RecoveryVerify, default);
        Assert.False(verify.IsBlocked);
        Assert.Contains("recovery_verify", verify.AllowedActions);
        var recoveryCheck = Assert.Single(verify.Checks, check => check.Code == "recovery_visible_row_mismatch");
        Assert.False(recoveryCheck.BlocksOperation);
        Assert.Equal("recovery", recoveryCheck.Category);
        Assert.Equal("sqlite_recovery_ledger", recoveryCheck.EvidenceSource);
        Assert.Equal(0, source.FullReads + source.IncrementalReads);
        Assert.Empty(sink.StreamLoads);

        var report = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.False(report.Succeeded);
        Assert.Equal("recovery_visible_row_mismatch", report.ErrorMessage);
        Assert.Equal(0, report.RowsRead);
        Assert.Equal(0, report.BatchesSent);
        Assert.Equal(0, source.FullReads);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
        var stillOpen = await store.GetOpenBatchesAsync(binding.Identity, default);
        Assert.Equal(2, stillOpen.Count);
        Assert.Contains(stillOpen, batch => batch.Label == unknownLabel);
        Assert.Contains(stillOpen, batch => batch.Label == visibleLabel);
    }

    // ---------------------------------------------------------------------------------------------
    // Ambiguous Dispatched batch: the existing read-only coordinator may verify it, never resend it.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_RestartAfterPublishTimeout_RechecksOnceIntoVerified_AndStillCommits()
    {
        var db = NewDb();
        var sink = new LookupSink();
        var source = new CountingSource();
        var table = W205Table() with
        {
            Initialization = InitializationMode.FromTime,
            InitialTime = DateTimeOffset.UnixEpoch
        };
        var config = Config(db, "http://127.0.0.1:1", table);
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var failed = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        Assert.False(failed.Succeeded);
        var identity = ExecutionBindingFactory.Bind(config, table).Identity;
        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.NotEqual(BatchStage.Verified, open.Stage);

        sink.Lookup = new StreamLoadResult("", "VISIBLE", 2, 0, 0, null, LoadState.Visible);
        var recovered = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(1, sink.Sends);   // the ambiguous original PUT is never re-sent
        Assert.Equal(1, sink.Queries); // exactly one read-only recheck through the sink
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.NotNull(await store.GetCheckpointAsync(identity, default));
    }

    // ---------------------------------------------------------------------------------------------
    // Old plugin / probe-less in-memory target stays compatible; raw Preflight still shows findings.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_LegacySourceAndTargetWithoutProbe_DoNotFailFullRun_AndPreflightReportsNotChecked()
    {
        var db = NewDb();
        var source = new SyncEngineServiceTests.FakeSourceAdapter();
        var sink = new SyncEngineServiceTests.FakeDorisSink();
        var table = W205Table() with { PrimaryKeys = [] };
        var config = Config(db, "http://127.0.0.1:1", table);
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncFull, default);
        Assert.False(preflight.IsBlocked);
        var noProbe = Assert.Single(preflight.Checks, check => check.Code == "target_probe_not_supported");
        Assert.False(noProbe.BlocksOperation);
        Assert.Equal(PreflightCheckStatus.NotChecked, noProbe.Status);

        var run = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.True(run.Succeeded, run.ErrorMessage);
        Assert.Equal(5, run.RowsLoaded);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Single(sink.RefreshedMvs);
        Assert.NotNull(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // MLOG Fix03 regression protection: the new gate must not add any extra capability probe.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W205_MlogFull_StillProbesExactlyTwice_AndPassesTheUnifiedGate()
    {
        var db = NewDb();
        var config = SyncEngineServiceTests.CreateConfig(db);
        var table = config.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = null
        };
        config = config with { Tables = [table] };
        var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var sink = new SyncEngineServiceTests.FakeDorisSink();
        var store = new SqliteStateStore(db);
        var engine = new SyncEngineService([source], sink, store);

        var report = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(2, source.ProbeCount);
        Assert.True(report.RowsRead > 0);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.NotNull(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
    }

    // ----- configuration and target metadata fixtures --------------------------------------------

    private static LetheWakeConfig Config(string db, string endpoint, TableSyncConfig table) => new()
    {
        ProjectName = "w205-project",
        StateDbPath = db,
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["mes_oracle"] = new SourceConnectionConfig
            {
                Kind = SourceKind.Oracle,
                InstanceId = "w205-oracle-01"
            }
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

    private static TableSyncConfig W205Table() => new()
    {
        Name = "mes_work_order",
        PipelineId = "mes_work_order",
        Initialization = InitializationMode.RequireFull,
        SourceName = "mes_oracle",
        SourceTable = "WORK_ORDER",
        TargetTable = "ods_mes_work_order",
        Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
        PrimaryKeys = ["ORDER_ID"],
        UpdateTimeColumn = "UPDATE_TIME",
        Parallelism = 1,
        WriteParallelism = 1,
        BatchRowCount = 5,
        MaxBatchBytes = 16 * 1024 * 1024,
        LookbackSeconds = 120,
        DownstreamMaterializedViews = ["dws_mes_order_wide"]
    };

    private static DorisSqlQueryResult DescribeFailure(DorisSqlFailureKind failure, int mysqlErrorNumber) =>
        new()
        {
            Failure = failure,
            MySqlErrorNumber = mysqlErrorNumber,
            ErrorCode = failure switch
            {
                DorisSqlFailureKind.TableMissing => "sql_table_missing",
                DorisSqlFailureKind.PermissionDenied => "sql_permission_denied",
                _ => null
            }
        };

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

    // ----- recovery-ledger fixture (real SqliteStateStore evidence) -------------------------------

    private static TransferBatch Batch(string label, BatchStage stage = BatchStage.Dispatched) =>
        new(label, "run-w205", SyncMode.Full, "split-1", 0, Digest, ExpectedRows, null, null, stage)
        {
            Binding = null,
            LayoutHash = "layout-v1",
            SourceRowEnd = 200_000
        };

    private static BatchRowCounts RowCounts(long loaded = ExpectedRows) => new()
    {
        LoadedRows = loaded,
        FilteredRows = 0,
        TotalRows = loaded,
        UnselectedRows = 0
    };

    private static BatchEvidence EvidenceFor(
        RecoveryBatchAnchor anchor, string remoteState, BatchRowCounts? rows) => new()
    {
        ProjectName = anchor.Identity.ProjectName,
        PipelineId = anchor.Identity.PipelineId,
        MappingHash = anchor.Identity.MappingHash,
        TargetKey = anchor.Identity.TargetKey,
        TargetInstance = anchor.Target.TargetInstance,
        TargetDatabase = anchor.Target.TargetDatabase,
        TargetTable = anchor.Target.TargetTable,
        Label = anchor.Label,
        Digest = anchor.Digest,
        Range = anchor.Range,
        Attempt = 1,
        Stage = BatchEvidenceStage.Observed,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = DateTimeOffset.UtcNow,
        RemoteState = remoteState,
        TransactionId = "w205-txn",
        Rows = rows
    };

    private static async Task CommitEvidenceAsync(
        SqliteStateStore store, ExecutionPlanBinding binding, TransferBatch batch,
        string remoteState, BatchRowCounts? rows, string observationId)
    {
        var anchor = RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, batch);
        var commit = new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = batch,
            Evidence = EvidenceFor(anchor, remoteState, rows),
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = 0,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                anchor.Label, 1, observationId)
        };
        var result = await store.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);
    }

    // ----- sources ---------------------------------------------------------------------------------

    private sealed class CountingSource : SyncEngineServiceTests.FakeSourceAdapter
    {
        public int FullReads { get; private set; }
        public int IncrementalReads { get; private set; }

        public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SplitSpec split,
            [EnumeratorCancellation] CancellationToken ct)
        {
            FullReads++;
            await foreach (var row in base.ReadSplitAsync(connection, table, split, ct))
            {
                yield return row;
            }
        }

        public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark? watermark,
            [EnumeratorCancellation] CancellationToken ct)
        {
            IncrementalReads++;
            await foreach (var row in base.ReadIncrementalAsync(connection, table, watermark, ct))
            {
                yield return row;
            }
        }
    }

    /// <summary>Three unconstrained Oracle NUMBER columns must all stay visible to StrategyAdvisor.</summary>
    private sealed class ThreeNumericSource : ISourceAdapter, ISourceCapabilityProbe
    {
        public int DescribeCount;
        public int ProbeCount;
        public int BusinessReads;
        public SourceKind Kind => SourceKind.Oracle;

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(
            SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
        {
            DescribeCount++;
            ColumnSchema[] columns =
            [
                new("ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
                new("AMOUNT", CanonicalType.Decimal, "NUMBER", true),
                new("TAX_AMOUNT", CanonicalType.Decimal, "NUMBER", true),
                new("DISCOUNT_AMOUNT", CanonicalType.Decimal, "NUMBER", true)
            ];
            return Task.FromResult(new TableSchema(table.SourceSchema, table.SourceTable, columns, "w205-numeric-fp"));
        }

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SplitSpec>>([new FullScanSplit("s0")]);

        public async IAsyncEnumerable<RowRecord> ReadSplitAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SplitSpec split,
            [EnumeratorCancellation] CancellationToken ct)
        {
            BusinessReads++;
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark? watermark,
            [EnumeratorCancellation] CancellationToken ct)
        {
            BusinessReads++;
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<RowRecord> ReadPartitionAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly partitionDay,
            [EnumeratorCancellation] CancellationToken ct)
        {
            BusinessReads++;
            await Task.Yield();
            yield break;
        }

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>([]);

        public Task AcknowledgeWatermarkAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark watermark,
            CancellationToken ct) => Task.CompletedTask;

        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
        {
            ProbeCount++;
            return Task.FromResult(new SourceCapabilityFacts
            {
                TimeBoundary = new SourceTimeBoundaryFacts
                {
                    DatabaseRole = SourceDatabaseRole.Primary,
                    SafeVisibleCommitBoundaryUtc = DateTimeOffset.UtcNow.AddMinutes(5)
                },
                Mlog = new SourceMlogSequenceFacts
                {
                    HasSequenceColumn = true,
                    DedicatedMlog = true,
                    SafeNonZeroStartSequence = 9000,
                    MaxObservedSequence = 9010,
                    SourceLogCleanupAllowed = true
                }
            });
        }
    }

    // ----- real target wrappers and fake read-only SQL seam -----------------------------------------

    private sealed class W205SqlExecutor : IDorisSqlQueryExecutor
    {
        public Func<SqlStatement, DorisSqlQueryResult> Handler { get; set; } =
            _ => new DorisSqlQueryResult();
        public List<SqlStatement> Statements { get; } = [];

        public Task<DorisSqlQueryResult> QueryAsync(
            DorisSinkConfig sink, SqlStatement statement, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Statements.Add(statement);
            return Task.FromResult(Handler(statement));
        }
    }

    /// <summary>
    /// Observes refresh calls while delegating every transport/probe operation to the real
    /// DorisStreamLoadSink (so the DESC probe, HTTP Stream Load and evidence rules are genuine).
    /// </summary>
    private sealed class ObservedDorisSink(DorisStreamLoadSink inner)
        : IDorisSink, IDorisTransportDetailProvider, ITargetReadinessProbe
    {
        public int Refreshes;
        public int ProbeCalls;

        public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(
            DorisSinkConfig sink, TableSyncConfig table, TableSchema? expectedSchema, CancellationToken ct)
        {
            ProbeCalls++;
            return inner.ProbeTargetReadinessAsync(sink, table, expectedSchema, ct);
        }

        public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) =>
            inner.TestConnectionAsync(sink, ct);

        public Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct) =>
            inner.WriteStreamLoadAsync(sink, table, payload, label, compression, temporaryPartitionName, ct);

        public Task<BatchTransportOutcome> WriteStreamLoadDetailedAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct) =>
            inner.WriteStreamLoadDetailedAsync(sink, table, payload, label, compression,
                temporaryPartitionName, ct);

        public Task<BatchTransportOutcome> QueryLoadDetailedAsync(
            DorisSinkConfig sink, string label, CancellationToken ct) =>
            inner.QueryLoadDetailedAsync(sink, label, ct);

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) =>
            inner.ComputePartitionFingerprintsAsync(sink, table, fromDay, toDay, ct);

        public Task<string> CreateTemporaryPartitionAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) =>
            inner.CreateTemporaryPartitionAsync(sink, table, partitionDay, ct);

        public Task ReplacePartitionWithTemporaryAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay,
            string temporaryPartitionName, CancellationToken ct) =>
            inner.ReplacePartitionWithTemporaryAsync(sink, table, partitionDay, temporaryPartitionName, ct);

        public Task DropTemporaryPartitionIfExistsAsync(
            DorisSinkConfig sink, TableSyncConfig table, string temporaryPartitionName,
            CancellationToken ct) =>
            inner.DropTemporaryPartitionIfExistsAsync(sink, table, temporaryPartitionName, ct);

        public Task RefreshMaterializedViewsAsync(
            DorisSinkConfig sink, IReadOnlyList<string> materializedViews, CancellationToken ct)
        {
            Refreshes++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(
            DorisSinkConfig sink, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>(
            [
                new("dws_mes_order_wide", sink.Database, "NORMAL", true, "AUTO", "SUCCESS",
                    DateTimeOffset.UtcNow.ToString("O"), null, null)
            ]);

        public Task ExecuteWideTableCommandAsync(
            DorisSinkConfig sink, WideTableConfig definition, CancellationToken ct) => Task.CompletedTask;

        public Task DropMaterializedViewIfExistsAsync(
            DorisSinkConfig sink, string materializedViewName, CancellationToken ct) => Task.CompletedTask;

        public Task<WideTablePreviewResult> PreviewWideTableAsync(
            DorisSinkConfig sink, string wideTableName, int limit, CancellationToken ct) =>
            Task.FromResult(new WideTablePreviewResult(wideTableName, [], []));
    }

    /// <summary>
    /// Publish-timeout then read-only lookup sink, mirroring the real restart recovery contract:
    /// a lookup can prove the ambiguous batch, but no resend is permitted.
    /// </summary>
    private sealed class LookupSink : SyncEngineServiceTests.FakeDorisSink, IDorisRecovery
    {
        public StreamLoadResult Lookup { get; set; } =
            new("", "UNKNOWN", null, null, 0, "load_query_unavailable");
        public int Sends { get; private set; }
        public int Queries { get; private set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            Sends++;
            return Task.FromResult(new StreamLoadResult(label, "Publish Timeout", 2, 0, payload.Length, null));
        }

        public Task<StreamLoadResult> QueryLoadAsync(
            DorisSinkConfig sink, string label, CancellationToken ct)
        {
            Queries++;
            return Task.FromResult(Lookup with { Label = label });
        }
    }
}
