using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Storage.Sqlite;

namespace LetheWake.RecoveryProbe;

/// <summary>
/// An external test process exercises the real engine and SQLite commit journal.
/// Only the source and remote service are simulated. Their files survive a hard kill.
/// </summary>
public sealed class Program(string directory, string stage) : IProgressSink, ISourceAdapter, IDorisSink
{
    public const string ScriptStage = "script-dispatched";
    public const string ReplaceStage = "partition-replaced";
    public const string View = "orders_daily";
    private static readonly DateOnly s_partition = new(2026, 12, 10);
    private readonly string _events = Path.Combine(directory, "events.log");
    private readonly string _receipt = Path.Combine(directory, "receipt.json");
    public SourceKind Kind => SourceKind.Oracle;

    public static async Task<int> Main(string[] args)
    {
        var directory = args[0];
        var stage = args[1];
        var alternate = args[2] is "alias" or "other-target";
        var probe = new Program(directory, stage);
        var table = new TableSyncConfig
        {
            Name = alternate ? "alias" : "orders",
            PipelineId = alternate ? "other-id" : "stable",
            SourceName = "source",
            SourceTable = "ORDERS",
            TargetTable = args[2] == "other-target" ? "ods_other" : "ods_orders",
            Columns = ["ID", "CREATED"],
            PrimaryKeys = ["ID"],
            PartitionColumn = "CREATED",
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_ORDERS",
            DedicatedOracleMlog = true,
            PurgeOracleMlogAfterSync = true,
            Initialization = InitializationMode.FromSequence,
            InitialSequence = 0,
            Parallelism = 1,
            WriteParallelism = 1
        };
        var config = new LetheWakeConfig
        {
            ProjectName = alternate ? "competing-project" : "recovery-fixture",
            Limits = new ResourceLimits { MaxConcurrentTables = 1 },
            StateDbPath = Path.Combine(directory, "state.db"),
            Sources = new() { ["source"] = new SourceConnectionConfig { InstanceId = "isolated" } },
            Doris = new DorisSinkConfig { Database = "test", ClusterId = "isolated", Compression = CompressionKind.None },
            Tables = [table],
            WideTables =
            [
                new WideTableConfig
                {
                    Name = View,
                    Kind = args[2] == ScriptStage ? WideTableKind.SqlScript : WideTableKind.AsyncMv,
                    UpstreamTables = [table.Name],
                    QuerySql = "fixture_statement"
                }
            ]
        };
        var store = new SqliteStateStore(config.StateDbPath);
        await store.InitializeAsync(default);
        var identity = TablePlan.Create(config, table).Identity;
        var before = await Snapshot.ReadAsync(store, identity);
        var engine = new SyncEngineService([probe], probe, store, progress: probe);
        var report = args[2] == ReplaceStage
            ? await engine.RebuildPartitionAsync(config, table, s_partition, default)
            : await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        var after = await Snapshot.ReadAsync(store, identity);
        var result = new ProbeResult(before, after, report);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    public sealed record Snapshot(long? Sequence, BatchStage[] Batches, OperationState[] Operations)
    {
        internal static async Task<Snapshot> ReadAsync(IRecoveryStore store, PipelineIdentity identity)
        {
            var watermark = await store.GetCheckpointAsync(identity, default);
            var batches = await store.GetOpenBatchesAsync(identity, default);
            var pending = await store.GetPendingAsync(identity, default);
            return new Snapshot(watermark?.LastSequence, batches.Select(b => b.Stage).ToArray(), pending.Select(p => p.State).ToArray());
        }
    }

    public sealed record ProbeResult(Snapshot Before, Snapshot After, SyncRunReport Report);

    public void Report(string table, string current, long rows)
    {
        if (current != stage) return;
        // The test runner terminates us here, with locks still held, before finally blocks can execute.
        File.WriteAllText(Path.Combine(directory, "ready"), current);
        Thread.Sleep(TimeSpan.FromSeconds(45));
        throw new TimeoutException("test_runner_did_not_kill_child");
    }

    private void Record(string action) => File.AppendAllText(_events, action + Environment.NewLine);

    public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig c, TableSyncConfig t, CancellationToken ct)
    {
        ColumnSchema[] columns =
        [
            new("ID", CanonicalType.Int64, "NUMBER", false, 12, 0, IsPrimaryKey: true),
            new("CREATED", CanonicalType.DateTime, "DATE", false)
        ];
        return Task.FromResult(new TableSchema(null, t.SourceTable, columns, SchemaFingerprint.Compute(null, t.SourceTable, columns)));
    }

    public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig c, TableSyncConfig t,
        SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        Record($"read:{watermark?.LastSequence}");
        if ((watermark?.LastSequence ?? 0) < 1)
        {
            yield return new RowRecord([7L, new DateTime(2026, 12, 10)], WatermarkSequence: 1);
        }
    }

    public Task AcknowledgeWatermarkAsync(SourceConnectionConfig c, TableSyncConfig t, SyncWatermark watermark, CancellationToken ct)
    {
        Record($"ack:{watermark.LastSequence}");
        return Task.CompletedTask;
    }

    public Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
        ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporary, CancellationToken ct)
    {
        // At the adapter boundary the journal has already crossed Dispatched. No remote
        // receipt or write has been produced yet.
        Report(table.Name, "dispatched", 0);
        var receipt = new StreamLoadResult(label, "Success", 1, 0, payload.Length, null, TargetTable: table.TargetTable);
        File.WriteAllText(_receipt, JsonSerializer.Serialize(receipt));
        Record("put:" + label);
        return Task.FromResult(receipt);
    }

    public Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct)
    {
        Record("query:" + label);
        if (!File.Exists(_receipt))
            return Task.FromResult(new StreamLoadResult(label, "UNKNOWN", null, null, 0, "no_receipt"));
        var receipt = JsonSerializer.Deserialize<StreamLoadResult>(File.ReadAllText(_receipt))!;
        if (receipt.Label != label) throw new InvalidDataException("unexpected_label");
        return Task.FromResult(receipt);
    }

    public Task RefreshMaterializedViewsAsync(DorisSinkConfig sink, IReadOnlyList<string> names, CancellationToken ct)
    {
        foreach (var name in names) Record("refresh:" + name);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(DorisSinkConfig sink, CancellationToken ct)
    {
        Record("status");
        var time = DateTimeOffset.UtcNow.AddSeconds(1).ToString("O", CultureInfo.InvariantCulture);
        return Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>(
            [new DorisMaterializedViewStatus(View, sink.Database, "NORMAL", true, "AUTO", "SUCCESS", time, "100", null)]);
    }

    public Task ExecuteWideTableCommandAsync(DorisSinkConfig sink, WideTableConfig definition, CancellationToken ct)
    {
        Record("script");
        Report("orders", ScriptStage, 1);
        return Task.CompletedTask;
    }

    public Task TestConnectionAsync(SourceConnectionConfig c, CancellationToken ct) => throw new NotSupportedException();
    public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig c, TableSyncConfig t, CancellationToken ct) => throw new NotSupportedException();
    public IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig c, TableSyncConfig t, SplitSpec split, CancellationToken ct) => throw new NotSupportedException();
    public async IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig c, TableSyncConfig t,
        DateOnly day, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return new RowRecord([7L, day.ToDateTime(TimeOnly.MinValue)]);
    }

    private string Staged => Path.Combine(directory, "staged");
    private string Formal => Path.Combine(directory, "formal");

    private static Task<IReadOnlyList<PartitionFingerprint>> FingerprintAsync() =>
        Task.FromResult<IReadOnlyList<PartitionFingerprint>>([new PartitionFingerprint(s_partition, 1, 7, 12345)]);

    public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        SourceConnectionConfig c, TableSyncConfig t, DateOnly from, DateOnly to, CancellationToken ct) =>
        FingerprintAsync();

    public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        DorisSinkConfig s, TableSyncConfig t, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (!File.Exists(Formal)) throw new InvalidOperationException("formal_partition_missing");
        Record("verify-formal");
        return FingerprintAsync();
    }

    public Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
        DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct)
    {
        if (!File.Exists(Staged) || !File.Exists(_receipt)) throw new InvalidOperationException("incomplete_staging");
        Record("verify-staged");
        return FingerprintAsync();
    }

    public Task<string> CreateTemporaryPartitionAsync(DorisSinkConfig s, TableSyncConfig t, DateOnly day, CancellationToken ct)
    {
        File.WriteAllText(Staged, day.ToString("O", CultureInfo.InvariantCulture));
        Record("create-staged");
        return Task.FromResult("tp_demo");
    }

    public Task ReplacePartitionWithTemporaryAsync(DorisSinkConfig s, TableSyncConfig t, DateOnly day, string name, CancellationToken ct)
    {
        Record("replace");
        File.Move(Staged, Formal);
        return Task.CompletedTask;
    }

    public Task<bool?> TemporaryPartitionExistsAsync(DorisSinkConfig s, TableSyncConfig t, string name, CancellationToken ct)
    {
        Record("check-existing");
        return Task.FromResult<bool?>(File.Exists(Staged));
    }

    public Task DropTemporaryPartitionIfExistsAsync(DorisSinkConfig s, TableSyncConfig t, string name, CancellationToken ct)
    {
        File.Delete(Staged);
        return Task.CompletedTask;
    }
    public Task DropMaterializedViewIfExistsAsync(DorisSinkConfig s, string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<WideTablePreviewResult> PreviewWideTableAsync(DorisSinkConfig s, string name, int limit, CancellationToken ct) => throw new NotSupportedException();
}
