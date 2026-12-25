using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1-01 P0-1 regression: RunTableSyncAsync must consume one content-frozen snapshot from its first
/// synchronous statement onward. Every mutation below happens at an explicit async barrier (source
/// boundary capture / schema describe / recovery read) and the assertions inspect what the real
/// writer, refresh loop and temporary SQLite state actually observed. The unchanged control stays green.
/// </summary>
public sealed class W1Fix05SnapshotExecutionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix05-");

    private string Db => Path.Combine(_directory.FullName, "state.db");

    public void Dispose()
    {
        TestDatabase.Release(Db);
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
            // A still-open SQLite handle may delay directory removal on Windows; the OS temp cleanup owns it.
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Original independent review probes, run through the real engine + temporary SQLite.
    // ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreezeAcrossExecution_DoesNotLetBoundaryMutateDownstreamOrPrimaryKey(bool change)
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single();
        var sink = new WatchSink();
        var adapter = new ClockSource(() =>
        {
            if (!change)
            {
                return;
            }

            t.DownstreamMaterializedViews[0] = "other_mv";
            t.PrimaryKeys[0] = "QTY";
        });

        var report = await new SyncEngineService([adapter], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal("ORDER_ID", sink.LastKeys);
        Assert.DoesNotContain("other_mv", sink.RefreshedMvs);
        Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        Assert.Equal("ods_mes_work_order", sink.LastTargetTable);
        Assert.NotNull(await new SqliteStateStore(Db).GetWatermarkAsync(cfg.ProjectName, t.Name, default));
    }

    [Fact]
    public async Task CaptureBeforeWritingDoesNotLetCallerChangePrimaryKey()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single();
        var sink = new WatchSink();
        var adapter = new ClockSource(() => t.PrimaryKeys[0] = "QTY");

        var report = await new SyncEngineService([adapter], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal("ORDER_ID", sink.LastKeys);
        Assert.Equal(3, sink.StreamLoads.Count);
    }

    // ------------------------------------------------------------------------------------------------
    // Wider mutable-graph attacks at the same async boundary: columns, downstream script definition,
    // plugin connection directory and a full caller-side configuration reload.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ColumnsChangedAtBoundary_DoNotReachSourceOrWriter()
    {
        var cfg = CreateConfig(Db);
        // Pinning the fake schema fingerprint forces ResolveAndVerifySchemaAsync through DescribeAsync,
        // where the explicit async barrier mutates the caller's columns list.
        var t = cfg.Tables.Single() with { ExpectedSchemaFingerprint = "fake-fp" };
        cfg = cfg with { Tables = [t] };
        var sink = new WatchSink();
        var source = new DescribeHookSource(new FakeSourceAdapter(), () =>
        {
            t.Columns.Clear();
            t.Columns.Add("QTY");
        });

        var report = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal("ORDER_ID,QTY,CREATE_TIME,UPDATE_TIME", sink.LastColumns);
        Assert.Equal("ORDER_ID", sink.LastKeys);
        Assert.Equal(5, report.RowsRead);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("relink")]
    public async Task DownstreamScriptAddedAtBoundary_IsNotPlannedOrExecuted(string attack)
    {
        var cfg = CreateConfig(Db);
        if (attack == "relink")
        {
            cfg.WideTables.Add(new WideTableConfig
            {
                Name = "existing_script",
                Kind = WideTableKind.SqlScript,
                UpstreamTables = ["unrelated_table"],
                QuerySql = "DELETE FROM unrelated_table"
            });
        }

        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var sink = new WatchSink();
        var adapter = new ClockSource(() =>
        {
            if (attack == "add")
            {
                cfg.WideTables.Add(new WideTableConfig
                {
                    Name = "injected_script",
                    Kind = WideTableKind.SqlScript,
                    UpstreamTables = [t.Name],
                    QuerySql = "DROP TABLE injected"
                });
            }
            else
            {
                cfg.WideTables.Single(w => w.Name == "existing_script").UpstreamTables.Add(t.Name);
            }
        });

        var report = await new SyncEngineService([adapter], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Empty(sink.ExecutedScripts);
        Assert.DoesNotContain(await new SqliteStateStore(Db).GetPendingAsync(identity, default),
            op => op.Kind == OperationKind.Script);
    }

    [Fact]
    public async Task ConfigReloadAtBoundary_DoesNotChangeTargetPlanOrDownstreamWork()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var sink = new WatchSink();
        var adapter = new ClockSource(() =>
        {
            var reloaded = t with
            {
                TargetTable = "evil_target",
                Columns = ["QTY"],
                PrimaryKeys = ["QTY"],
                DownstreamMaterializedViews = ["evil_mv"]
            };
            cfg.Tables[0] = reloaded;
            cfg.Tables.Add(reloaded with { Name = "injected_table", PipelineId = "injected-pipeline" });
            cfg.WideTables.Add(new WideTableConfig
            {
                Name = "injected_script",
                Kind = WideTableKind.SqlScript,
                UpstreamTables = [t.Name],
                QuerySql = "DROP TABLE injected"
            });
        });

        var report = await new SyncEngineService([adapter], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal("ods_mes_work_order", sink.LastTargetTable);
        Assert.Equal("ORDER_ID", sink.LastKeys);
        Assert.Equal("ORDER_ID,QTY,CREATE_TIME,UPDATE_TIME", sink.LastColumns);
        Assert.DoesNotContain("evil_mv", sink.RefreshedMvs);
        Assert.Empty(sink.ExecutedScripts);
        Assert.NotNull(await new SqliteStateStore(Db).GetCheckpointAsync(identity, default));
    }

    [Fact]
    public async Task PluginDirectoryChangedAtDescribeBarrier_DoesNotRedirectExternalSink()
    {
        var cfg = CreateConfig(Db);
        var connector = new DirectorySinkConnector();
        var table = cfg.Tables.Single() with
        {
            TargetName = "audit",
            DownstreamMaterializedViews = [],
            PartitionColumn = null,
            Columns = [],
            PrimaryKeys = []
        };
        cfg = cfg with
        {
            Inspection = cfg.Inspection with { AutoHealOnMismatch = false },
            Connections = new Dictionary<string, PluginConnection>(StringComparer.OrdinalIgnoreCase)
            {
                ["audit"] = new PluginConnection("audit", "sink", "test.audit", "audit-01",
                    JsonDocument.Parse("{\"Directory\":\"./original-output\"}").RootElement.Clone(), "")
            },
            Tables = [table]
        };
        var source = new DescribeHookSource(new FakeSourceAdapter(), () =>
        {
            // A caller-side configuration reload while DescribeAsync is awaited.
            cfg.Connections["audit"] = cfg.Connections["audit"] with
            {
                Options = JsonDocument.Parse("{\"Directory\":\"./evil-output\"}").RootElement.Clone()
            };
        });
        using var external = new SingleEntryRegistry(new PluginEntry(connector, "test.audit.pkg", "1.0.0", "digest"));
        using var registry = ConnectorRegistry.Create([source], null, external);

        var report = await new SyncEngineService(registry, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(connector.Directories);
        Assert.All(connector.Directories, directory => Assert.Equal("./original-output", directory));
        Assert.True(connector.Writes > 0);
        Assert.Contains("ORDER_ID,QTY,CREATE_TIME,UPDATE_TIME", connector.ColumnSnapshots);
    }

    // ------------------------------------------------------------------------------------------------
    // Interruption before the retry: the retry must keep the old open batch, recheck instead of
    // resending, and still use the frozen table for the refresh decision.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RecoveryRetryAfterInterruption_UsesFrozenTable_NoResendOrInjectedDownstream()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single() with
        {
            Initialization = InitializationMode.FromTime,
            InitialTime = DateTimeOffset.UnixEpoch
        };
        cfg = cfg with { Tables = [t] };
        var identity = TablePlan.Create(cfg, t).Identity;
        var store = new SqliteStateStore(Db);
        var sink = new RetrySink();
        var mutate = false;
        var source = new RetrySource(() =>
        {
            if (!mutate)
            {
                return;
            }

            t.PrimaryKeys[0] = "QTY";
            t.Columns[0] = "QTY";
            t.DownstreamMaterializedViews[0] = "other_mv";
        });
        var engine = new SyncEngineService([source], sink, store);

        var first = await engine.RunTableSyncAsync(cfg, t, SyncMode.Incremental, default);
        Assert.False(first.Succeeded);
        Assert.NotEmpty(await store.GetOpenBatchesAsync(identity, default));

        sink.Lookup = new StreamLoadResult("", "VISIBLE", 1, 0, 0, null, LoadState.Visible);
        mutate = true;
        var second = await engine.RunTableSyncAsync(cfg, t, SyncMode.Incremental, default);

        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.Equal(1, sink.Sends);
        Assert.Equal(1, sink.Queries);
        Assert.DoesNotContain("other_mv", sink.RefreshedMvs);
        Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        Assert.Equal("ORDER_ID", sink.LastKeys);
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.NotNull(await store.GetCheckpointAsync(identity, default));
    }

    // ------------------------------------------------------------------------------------------------
    // Test doubles
    // ------------------------------------------------------------------------------------------------

    // ------------------------------------------------------------------------------------------------
    // W1 E → C2 wiring: full-mode Oracle MLOG is adjudicated before the first source read.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task MlogFullWithoutSequence_IsBlockedBeforeFirstRead_AndNeverWritesZero()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = null
        };
        cfg = cfg with { Tables = [t] };
        var source = new ProbeSource(new SourceCapabilityFacts
        {
            Mlog = new SourceMlogSequenceFacts
            {
                HasSequenceColumn = false,
                DedicatedMlog = true,
                BlockerCode = "mlog_sequence_column_missing"
            }
        });
        var sink = new WatchSink();

        var report = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.False(report.Succeeded);
        Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage);
        Assert.Equal(1, source.Probes);
        Assert.Equal(0, source.SplitReads);
        Assert.Empty(sink.StreamLoads);
        var saved = await new SqliteStateStore(Db).GetWatermarkAsync(cfg.ProjectName, t.Name, default);
        Assert.True(saved?.LastSequence is null, $"saved sequence={saved?.LastSequence}");
    }

    [Fact]
    public async Task MlogFullProbeKnownSafeStart_PersistsThatBoundary_NotZero()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = null
        };
        cfg = cfg with { Tables = [t] };
        var source = new ProbeSource(new SourceCapabilityFacts
        {
            Mlog = new SourceMlogSequenceFacts
            {
                HasSequenceColumn = true,
                DedicatedMlog = true,
                SafeNonZeroStartSequence = 9000,
                MaxObservedSequence = 9010
            }
        });
        var sink = new WatchSink();

        var report = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        // W1 fix02 (B): one probe before the full read plus one fresh re-probe after the writes were
        // verified and before the commit. Both observations are stable here, so the admitted 9000 stands.
        Assert.Equal(2, source.Probes);
        Assert.True(source.SplitReads > 0);
        var saved = await new SqliteStateStore(Db).GetWatermarkAsync(cfg.ProjectName, t.Name, default);
        Assert.Equal(9000, saved?.LastSequence);
    }

    // ------------------------------------------------------------------------------------------------
    // W1 P1-3 wiring: real ConfigDocument.Parse → SyncEngineService → RunCompressionResolver →
    // IBatchTarget.Open → real DorisStreamLoadSink → HTTP loopback. The test never pre-computes a
    // negotiated result and injects it: the engine has to call the run-level resolver itself.
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task EngineAutoCompression_413_NegotiatesZstdOnce_ActualHeaderAndBodyMatch()
    {
        var sql = BackendVersions("4.1.3");
        using var server = CompressionEchoServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var cfg = EngineCompressionConfig(server.BaseUrl, "Auto");
        var t = cfg.Tables.Single();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(5, report.RowsLoaded);
        Assert.Single(sql.Statements, statement => statement.Sql == "SHOW BACKENDS");
        var puts = server.Requests.Where(request => request.Method == "PUT").ToArray();
        Assert.NotEmpty(puts);
        Assert.All(puts, put => Assert.Equal("zstd", put.Header("compress_type")));
        Assert.Equal(5, puts.Sum(put => CountLines(DecompressBody(put.Body, put.Header("compress_type")))));
    }

    [Fact]
    public async Task EngineAutoCompression_UnknownBackend_FallsBackToNone_WithoutCompressionHeader()
    {
        var sql = BackendVersions("9.9.9-unknown");
        using var server = CompressionEchoServer();
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var cfg = EngineCompressionConfig(server.BaseUrl, "Auto");
        var t = cfg.Tables.Single();

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Single(sql.Statements, statement => statement.Sql == "SHOW BACKENDS");
        var puts = server.Requests.Where(request => request.Method == "PUT").ToArray();
        Assert.NotEmpty(puts);
        Assert.All(puts, put => Assert.Null(put.Header("compress_type")));
        Assert.Equal(5, puts.Sum(put => CountLines(put.Body)));
    }

    private W1BFakeSqlExecutor BackendVersions(params string[] versions)
    {
        // W2-05 fixture dispatch (Neon-authorized): the real SyncEngineService now executes a
        // read-only target readiness probe before the first business read. The original handler
        // ignored the statement, so a DESC would be answered with SHOW BACKENDS rows and be
        // classified as target_metadata_unavailable. Keep the original SHOW BACKENDS answer for
        // compression negotiation and answer the probe's DESC with matching target columns.
        IReadOnlyDictionary<string, string?>[] describeRows =
        [
            W1BTestSupport.Row(("Field", "ORDER_ID"), ("Type", "BIGINT"), ("Null", "NO"), ("Key", "PRI")),
            W1BTestSupport.Row(("Field", "QTY"), ("Type", "DECIMAL(18,4)"), ("Null", "YES"), ("Key", "")),
            W1BTestSupport.Row(("Field", "CREATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "NO"), ("Key", "PRI")),
            W1BTestSupport.Row(("Field", "UPDATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "YES"), ("Key", ""))
        ];
        return new()
        {
            Handler = statement => statement.Sql switch
            {
                "SHOW BACKENDS" => new DorisSqlQueryResult
                {
                    Rows = versions.Select((version, index) =>
                        W1BTestSupport.Row(("BackendId", (index + 1).ToString()), ("Alive", "true"),
                            ("Version", version))).ToArray()
                },
                _ when statement.Sql.StartsWith("DESC ", StringComparison.Ordinal) ||
                       statement.Sql.StartsWith("DESCRIBE ", StringComparison.Ordinal) =>
                    new DorisSqlQueryResult { Rows = describeRows },
                // SHOW CREATE TABLE (PartitionColumn is configured) intentionally has no row here:
                // DorisTargetReadinessProbe treats missing SHOW CREATE evidence as unknown, not as a
                // partition mismatch. Only the DESC column facts are needed for this fixture.
                _ => new DorisSqlQueryResult()
            }
        };
    }

    private static W1BLoopbackDorisServer CompressionEchoServer() => new(request =>
    {
        var label = request.Header("label") ?? string.Empty;
        var compressType = request.Header("compress_type");
        var body = compressType is null ? request.Body : DecompressBody(request.Body, compressType);
        var rows = CountLines(body);
        return W1BResponse.FromJson(200,
            $"{{\"Label\":\"{label}\",\"Status\":\"Success\",\"NumberLoadedRows\":{rows}," +
            $"\"NumberFilteredRows\":0,\"NumberTotalRows\":{rows}}}");
    });

    private static byte[] DecompressBody(byte[] body, string? compressType)
    {
        if (compressType is null)
        {
            return body;
        }

        using var input = new MemoryStream(body);
        using Stream stream = compressType switch
        {
            "zstd" => new ZstandardStream(input, CompressionMode.Decompress),
            "gz" => new GZipStream(input, CompressionMode.Decompress),
            _ => throw new InvalidOperationException($"unexpected compress_type: {compressType}")
        };
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static int CountLines(byte[] body) => body.Count(b => b == DorisRowEncoder.LineDelimiter);

    private LetheWakeConfig EngineCompressionConfig(string endpoint, string mode)
    {
        var stateJson = JsonSerializer.Serialize(Db);
        var json = $$"""
            {
              "ProjectName": "w1fix05-compress",
              "StateDbPath": {{stateJson}},
              "Sources": {
                "mes_oracle": { "Kind": "Oracle", "InstanceId": "w1fix05-oracle-01" }
              },
              "Doris": {
                "FeHttpEndpoints": "{{endpoint}}",
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "ods_mfg",
                "Username": "{{W1BTestSupport.Username}}",
                "Password": "{{W1BTestSupport.Password}}",
                "Compression": "Zstd",
                "CompressionMode": "{{mode}}",
                "MaxRetries": 0,
                "HttpTimeoutSeconds": 5
              },
              "Tables": [
                {
                  "Name": "mes_work_order",
                  "PipelineId": "mes_work_order",
                  "Initialization": "RequireFull",
                  "SourceName": "mes_oracle",
                  "SourceTable": "WORK_ORDER",
                  "TargetTable": "ods_mes_work_order",
                  "Columns": ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
                  "PrimaryKeys": ["ORDER_ID"],
                  "PartitionColumn": "CREATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Parallelism": 1,
                  "WriteParallelism": 1,
                  "BatchRowCount": 5,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """;
        return ConfigDocument.Parse(json, Path.Combine(_directory.FullName, "w1fix05-compress.json"));
    }

    private sealed class WatchSink : FakeDorisSink
    {
        public string? LastColumns;
        public string? LastKeys;
        public string? LastTargetTable;
        public readonly List<string> ExecutedScripts = [];

        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporaryPartitionName,
            CancellationToken ct)
        {
            LastColumns = string.Join(",", table.Columns);
            LastKeys = string.Join(",", table.PrimaryKeys);
            LastTargetTable = table.TargetTable;
            return base.WriteStreamLoadAsync(sink, table, payload, label, compression, temporaryPartitionName, ct);
        }

        public override Task ExecuteWideTableCommandAsync(DorisSinkConfig sink, WideTableConfig definition,
            CancellationToken ct)
        {
            ExecutedScripts.Add(definition.Name);
            return Task.CompletedTask;
        }
    }

    private sealed class ClockSource(Action onBoundary) : FakeSourceAdapter, ISourceBoundary
    {
        public Task<SyncWatermark> CaptureBoundaryAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct)
        {
            onBoundary();
            return Task.FromResult(new SyncWatermark(
                new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), null, DateTimeOffset.UtcNow));
        }
    }

    /// <summary>Delegating source whose DescribeTableAsync is the explicit async mutation barrier.</summary>
    private sealed class DescribeHookSource(ISourceAdapter inner, Action onDescribe) : ISourceAdapter
    {
        public SourceKind Kind => inner.Kind;

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) =>
            inner.TestConnectionAsync(connection, ct);

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct)
        {
            onDescribe();
            return inner.DescribeTableAsync(connection, table, ct);
        }

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) => inner.PlanFullSplitsAsync(connection, table, ct);

        public IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SplitSpec split, CancellationToken ct) => inner.ReadSplitAsync(connection, table, split, ct);

        public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, CancellationToken ct) =>
            inner.ReadIncrementalAsync(connection, table, watermark, ct);

        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) =>
            inner.ReadPartitionAsync(connection, table, partitionDay, ct);

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) => inner.ComputePartitionFingerprintsAsync(connection, table, fromDay, toDay, ct);

        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct) =>
            inner.AcknowledgeWatermarkAsync(connection, table, watermark, ct);
    }

    private sealed class RetrySource(Action onRead) : FakeSourceAdapter
    {
        public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            onRead();
            var stamp = DateTimeOffset.UnixEpoch.AddDays(1);
            yield return new RowRecord([1, 1, stamp.DateTime, stamp.DateTime], WatermarkTime: stamp);
        }
    }

    private sealed class ProbeSource(SourceCapabilityFacts facts) : FakeSourceAdapter, ISourceCapabilityProbe
    {
        public int Probes;
        public int SplitReads;

        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct)
        {
            Probes++;
            return Task.FromResult(facts);
        }

        public override IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, CancellationToken ct)
        {
            SplitReads++;
            return base.ReadSplitAsync(connection, table, split, ct);
        }
    }

    private sealed class RetrySink : FakeDorisSink, IDorisRecovery
    {
        public StreamLoadResult Lookup { get; set; } = new("", "UNKNOWN", null, null, 0, null);
        public int Sends { get; private set; }
        public int Queries { get; private set; }
        public string? LastKeys { get; private set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporaryPartitionName,
            CancellationToken ct)
        {
            Sends++;
            LastKeys = string.Join(",", table.PrimaryKeys);
            return Task.FromResult(new StreamLoadResult(label, "Publish Timeout", 1, 0, payload.Length, null));
        }

        public Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct)
        {
            Queries++;
            return Task.FromResult(Lookup with { Label = label });
        }
    }

    private sealed class DirectorySinkConnector : ISinkConnector, IWriteSession
    {
        public readonly List<string?> Directories = [];
        public readonly List<string> ColumnSnapshots = [];
        public int Writes { get; private set; }

        public ProviderDescriptor Descriptor { get; } = new("test.audit", "sink", 1, 1,
            ["write", "verify", "upsert"],
            [new("Directory", "string", "目录", "Directory", true)]);

        public IWriteSession Open(PluginConnection connection)
        {
            Directories.Add(connection.Options.GetProperty("Directory").GetString());
            return this;
        }

        public Task TestConnectionAsync(CancellationToken ct) => Task.CompletedTask;

        public IBatchEncoder CreateEncoder(IReadOnlyList<string> columns)
        {
            ColumnSnapshots.Add(string.Join(",", columns));
            return new CountingEncoder();
        }

        public Task<WriteReceipt> WriteAsync(WriteRequest request, CancellationToken ct)
        {
            Writes++;
            ColumnSnapshots.Add(string.Join(",", request.Columns));
            return Task.FromResult(new WriteReceipt(request.Label, request.TargetTable, LoadState.Visible,
                request.ExpectedRows, 0));
        }

        public Task<WriteReceipt> QueryAsync(string targetTable, string label, CancellationToken ct) =>
            Task.FromResult(new WriteReceipt(label, targetTable, LoadState.Visible, 0, 0));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class CountingEncoder : IBatchEncoder
        {
            private int _rows;

            public int WrittenBytes => _rows;

            public void AppendRow(RowRecord row) => _rows++;

            public IEncodedBatch Detach()
            {
                var buffer = new byte[_rows + 1];
                buffer[0] = (byte)_rows;
                _rows = 0;
                return new ByteBatch(buffer);
            }

            public void Dispose()
            {
            }
        }

        private sealed class ByteBatch(byte[] buffer) : IEncodedBatch
        {
            public ReadOnlyMemory<byte> Memory => buffer;

            public void Dispose()
            {
            }
        }
    }

    private sealed class SingleEntryRegistry(PluginEntry entry) : IConnectorRegistry
    {
        public IReadOnlyList<PluginEntry> Entries { get; } = [entry];

        public IReadOnlyList<PluginDiagnostic> Diagnostics => [];

        public string CatalogVersion => "test";

        public void Dispose()
        {
        }
    }
}
