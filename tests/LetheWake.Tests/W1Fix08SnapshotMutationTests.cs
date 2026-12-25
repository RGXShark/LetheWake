using System.Runtime.CompilerServices;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for W1-01 / P0-1: the real SyncEngineService and
/// SqliteStateStore must consume only one frozen snapshot. Mutations happen at explicit async
/// barriers (boundary capture / schema describe / incremental read); the writer and downstream
/// counters show what the engine actually used.
/// </summary>
public sealed class W1Fix08SnapshotMutationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix08-snap-");

    public void Dispose()
    {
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

    private string NewDb() => Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public async Task W1Fix08_BoundaryMutation_PrimaryKeyColumnsDownstreamMv_AllFrozen()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            var t = cfg.Tables.Single();
            var identity = TablePlan.Create(cfg, t).Identity;
            var sink = new WatchSink();
            var changed = false;
            var source = new BoundarySource(() =>
            {
                if (changed)
                {
                    return;
                }

                changed = true;
                t.PrimaryKeys[0] = "QTY";
                t.Columns[0] = "QTY";
                t.DownstreamMaterializedViews[0] = "other_mv";
            });

            var report = await new SyncEngineService([source], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal("ORDER_ID", sink.LastKeys);
            Assert.Equal("ORDER_ID,QTY,CREATE_TIME,UPDATE_TIME", sink.LastColumns);
            Assert.Equal("ods_mes_work_order", sink.LastTargetTable);
            Assert.DoesNotContain("other_mv", sink.RefreshedMvs);
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
            Assert.Equal(3, sink.StreamLoads.Count);
            Assert.NotNull(await new SqliteStateStore(db).GetCheckpointAsync(identity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_BoundaryAddedWideTableScript_IsNotExecuted_NoScriptPending()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            var t = cfg.Tables.Single();
            var identity = TablePlan.Create(cfg, t).Identity;
            var sink = new WatchSink();
            var source = new BoundarySource(() => cfg.WideTables.Add(new WideTableConfig
            {
                Name = "w1fix08_injected_script",
                Kind = WideTableKind.SqlScript,
                UpstreamTables = [t.Name],
                QuerySql = "DROP TABLE injected"
            }));

            var report = await new SyncEngineService([source], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Empty(sink.ExecutedScripts);
            Assert.DoesNotContain(await new SqliteStateStore(db).GetPendingAsync(identity, default),
                op => op.Kind == OperationKind.Script);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_ConfigReloadAtBoundary_DoesNotChangeTargetPlanOrDownstreamWork()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            var t = cfg.Tables.Single();
            var identity = TablePlan.Create(cfg, t).Identity;
            var sink = new WatchSink();
            var source = new BoundarySource(() =>
            {
                var reloaded = t with
                {
                    TargetTable = "w1fix08_evil_target",
                    Columns = ["QTY"],
                    PrimaryKeys = ["QTY"],
                    DownstreamMaterializedViews = ["w1fix08_evil_mv"]
                };
                cfg.Tables[0] = reloaded;
                cfg.Tables.Add(reloaded with { Name = "w1fix08_injected_table", PipelineId = "w1fix08-injected" });
                cfg.WideTables.Add(new WideTableConfig
                {
                    Name = "w1fix08_injected_script",
                    Kind = WideTableKind.SqlScript,
                    UpstreamTables = [t.Name],
                    QuerySql = "DROP TABLE injected"
                });
            });

            var report = await new SyncEngineService([source], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal("ods_mes_work_order", sink.LastTargetTable);
            Assert.Equal("ORDER_ID", sink.LastKeys);
            Assert.Equal("ORDER_ID,QTY,CREATE_TIME,UPDATE_TIME", sink.LastColumns);
            Assert.DoesNotContain("w1fix08_evil_mv", sink.RefreshedMvs);
            Assert.Empty(sink.ExecutedScripts);
            Assert.NotNull(await new SqliteStateStore(db).GetCheckpointAsync(identity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_PluginDirectoryChangedAtDescribeBarrier_DoesNotRedirectExternalSink()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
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
                cfg.Connections["audit"] = cfg.Connections["audit"] with
                {
                    Options = JsonDocument.Parse("{\"Directory\":\"./evil-output\"}").RootElement.Clone()
                };
            });
            using var external = new SingleEntryRegistry(
                new PluginEntry(connector, "test.audit.pkg", "1.0.0", "digest"));
            using var registry = ConnectorRegistry.Create([source], null, external);

            var report = await new SyncEngineService(registry, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.NotEmpty(connector.Directories);
            Assert.All(connector.Directories, directory => Assert.Equal("./original-output", directory));
            Assert.True(connector.Writes > 0);
            Assert.Contains("ORDER_ID,QTY,CREATE_TIME,UPDATE_TIME", connector.ColumnSnapshots);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_CredentialRotation_KeepsTrustedBinding_AndStillRuns()
    {
        var db1 = NewDb();
        var db2 = NewDb();
        try
        {
            var cfg1 = CreateConfig(db1);
            var first = ExecutionBindingFactory.Bind(cfg1, cfg1.Tables.Single());
            var report1 = await new SyncEngineService([new FakeSourceAdapter()], new FakeDorisSink(),
                    new SqliteStateStore(db1))
                .RunTableSyncAsync(cfg1, cfg1.Tables.Single(), SyncMode.Full, default);
            Assert.True(report1.Succeeded, report1.ErrorMessage);

            var cfg2 = CreateConfig(db2);
            cfg2 = cfg2 with
            {
                Doris = cfg2.Doris with
                {
                    Username = "w1fix08_rotated_user",
                    Password = "w1fix08_rotated_password"
                }
            };
            var second = ExecutionBindingFactory.Bind(cfg2, cfg2.Tables.Single());
            Assert.Equal(first.Identity, second.Identity);
            Assert.Equal(first.MappingHash, second.MappingHash);
            Assert.Equal(first.TargetKey, second.TargetKey);

            var report2 = await new SyncEngineService([new FakeSourceAdapter()], new FakeDorisSink(),
                    new SqliteStateStore(db2))
                .RunTableSyncAsync(cfg2, cfg2.Tables.Single(), SyncMode.Full, default);
            Assert.True(report2.Succeeded, report2.ErrorMessage);
        }
        finally
        {
            TestDatabase.Release(db1);
            TestDatabase.Release(db2);
        }
    }

    [Fact]
    public async Task W1Fix08_RetryAfterInterruption_UsesFrozenSnapshot_NoResendOrInjectedDownstream()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            var t = cfg.Tables.Single() with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            cfg = cfg with { Tables = [t] };
            var identity = TablePlan.Create(cfg, t).Identity;
            var store = new SqliteStateStore(db);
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
        finally
        {
            TestDatabase.Release(db);
        }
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

    private sealed class BoundarySource(Action onBoundary) : FakeSourceAdapter, ISourceBoundary
    {
        public Task<SyncWatermark> CaptureBoundaryAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct)
        {
            onBoundary();
            return Task.FromResult(new SyncWatermark(
                new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), null, DateTimeOffset.UtcNow));
        }
    }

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

        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection, TableSyncConfig table,
            DateOnly partitionDay, CancellationToken ct) =>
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