using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Shared plumbing for the W1C1 (dual writer barrier / drain / buffer ownership) tests.</summary>
internal sealed class W1C1Harness : IAsyncDisposable
{
    private W1C1Harness(DirectoryInfo directory, LetheWakeConfig config, TableSyncConfig table,
        SqliteStateStore store, PipelineIdentity identity, W1C1Source source)
    {
        TempDirectory = directory;
        Config = config;
        Table = table;
        Store = store;
        Identity = identity;
        Source = source;
    }

    public DirectoryInfo TempDirectory { get; }
    public LetheWakeConfig Config { get; }
    public TableSyncConfig Table { get; }
    public SqliteStateStore Store { get; }
    public PipelineIdentity Identity { get; }
    public W1C1Source Source { get; }
    public string DbPath => Config.StateDbPath;

    public static W1C1Harness Create(int rows = 10, int writeParallelism = 2, int parallelism = 1, int batchRows = 1)
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("lw-w1c1-");
        var dbPath = Path.Combine(directory.FullName, "state.db");
        var baseConfig = SyncEngineServiceTests.CreateConfig(dbPath);
        var table = baseConfig.Tables[0] with
        {
            BatchRowCount = batchRows,
            MaxBatchBytes = 1024 * 1024,
            Parallelism = parallelism,
            WriteParallelism = writeParallelism
        };
        var config = baseConfig with
        {
            Tables = [table],
            Doris = baseConfig.Doris with { Compression = CompressionKind.None }
        };
        var store = new SqliteStateStore(dbPath);
        var identity = TablePlan.Create(config, table).Identity;
        return new W1C1Harness(directory, config, table, store, identity, new W1C1Source(rows));
    }

    public SyncEngineService Engine(IDorisSink sink, IStateStore? stateStore = null) =>
        new([Source], sink, stateStore ?? Store);

    public ValueTask DisposeAsync()
    {
        TestDatabase.Release(DbPath);
        try
        {
            TempDirectory.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>A single-split source that yields deterministic rows (default 10) for the barrier scenarios.</summary>
internal sealed class W1C1Source(int rows) : ISourceAdapter
{
    private static readonly DateTimeOffset s_watermark = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    public SourceKind Kind => SourceKind.Oracle;
    public int Reads { get; private set; }

    public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => Task.CompletedTask;

    public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table,
        CancellationToken ct)
    {
        ColumnSchema[] columns =
        [
            new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
            new("QTY", CanonicalType.Decimal, "NUMBER", true, 18, 4),
            new("CREATE_TIME", CanonicalType.DateTime, "DATE", false),
            new("UPDATE_TIME", CanonicalType.DateTime, "DATE", true)
        ];
        return Task.FromResult(new TableSchema(table.SourceSchema, table.SourceTable, columns, "w1c1-fp"));
    }

    public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
        TableSyncConfig table, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SplitSpec>>([new FullScanSplit("s0")]);

    public async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
        TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
    {
        Reads++;
        for (var i = 1; i <= rows; i++)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new RowRecord([(long)i, i * 10m, s_watermark.Date, s_watermark.DateTime],
                RowOperation.Upsert, s_watermark);
        }
    }

    public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
        TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield break;
    }

    public async IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
        TableSyncConfig table, DateOnly partitionDay, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield break;
    }

    public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
        CancellationToken ct) => Task.FromResult<IReadOnlyList<PartitionFingerprint>>([]);

    public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
        SyncWatermark watermark, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Doris sink whose per-ordinal behavior is supplied by the test. It still records calls and read-completion
/// marks so the following invariants are observable: never more than one PUT per ordinal, and every pooled
/// buffer is returned strictly after the sink last read its payload.
/// </summary>
internal sealed class W1C1Sink(TransferRunDiagnostics trace) : SyncEngineServiceTests.FakeDorisSink
{
    public ConcurrentDictionary<int, int> Calls { get; } = new();
    public ConcurrentDictionary<int, string> PayloadSha { get; } = new();
    public ConcurrentDictionary<int, long> ReadDoneSequence { get; } = new();
    public ConcurrentDictionary<int, long>? ReadStartedSequence { get; set; }

    public Func<int, ReadOnlyMemory<byte>, string, CancellationToken, Task<StreamLoadResult>>? Handler { get; set; }

    public static int OrdinalOf(string label) =>
        int.Parse(label.Split('_')[3], CultureInfo.InvariantCulture);

    public static string Sha256(ReadOnlyMemory<byte> payload) =>
        Convert.ToHexStringLower(SHA256.HashData(payload.Span));

    public static StreamLoadResult Ok(string label, int bytes, long rows = 1) =>
        new(label, "Success", rows, 0, bytes, "OK");

    public string RecordRead(int ordinal, ReadOnlyMemory<byte> payload)
    {
        var sha = Sha256(payload);
        PayloadSha[ordinal] = sha;
        ReadDoneSequence[ordinal] = trace.Mark("sink_read_done", ordinal.ToString(CultureInfo.InvariantCulture));
        return sha;
    }

    public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
        ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporaryPartitionName,
        CancellationToken ct)
    {
        var ordinal = OrdinalOf(label);
        Calls.AddOrUpdate(ordinal, 1, (_, count) => count + 1);
        lock (StreamLoads)
        {
            StreamLoads.Add((label, temporaryPartitionName));
        }

        return Handler is { } handler
            ? handler(ordinal, payload, label, ct)
            : Task.FromResult(Ok(label, payload.Length));
    }
}

/// <summary>
/// IStateStore/IRecoveryStore decorator recording every lock acquisition/release onto the shared trace timeline.
/// This makes the execution-lease release ordering (last, after all in-flight reads, reverse acquisition order)
/// directly assertable without touching the owning SyncEngineService.
/// </summary>
internal class W1C1RecordingStateStore(SqliteStateStore inner, TransferRunDiagnostics trace)
    : IStateStore, IRecoveryStore
{
    private readonly object _gate = new();

    public List<string> AcquireOrder { get; } = [];
    public List<string> ReleaseOrder { get; } = [];
    public List<long> ReleaseSequences { get; } = [];
    public List<long> AcquireSequences { get; } = [];

    public Task InitializeAsync(CancellationToken ct) => inner.InitializeAsync(ct);

    public async ValueTask<IAsyncDisposable?> TryAcquireTableLockAsync(string projectName, string tableName,
        CancellationToken ct)
    {
        var handle = await inner.TryAcquireTableLockAsync(projectName, tableName, ct);
        if (handle is null) return null;
        var key = projectName + "/" + tableName;
        lock (_gate)
        {
            AcquireOrder.Add(key);
            AcquireSequences.Add(trace.Mark("lock_acquire", key));
        }

        return new TrackedHandle(handle, this, key);
    }

    internal async ValueTask ReleaseAsync(IAsyncDisposable handle, string key)
    {
        await handle.DisposeAsync();
        lock (_gate)
        {
            ReleaseOrder.Add(key);
            ReleaseSequences.Add(trace.Mark("lock_release", key));
        }
    }

    public Task<SyncWatermark?> GetWatermarkAsync(string projectName, string tableName, CancellationToken ct) =>
        inner.GetWatermarkAsync(projectName, tableName, ct);

    public Task<IReadOnlyList<StoredWatermarkEntry>> GetAllWatermarksAsync(string projectName, CancellationToken ct) =>
        inner.GetAllWatermarksAsync(projectName, ct);

    public Task SaveWatermarkAsync(string projectName, string tableName, SyncWatermark watermark, CancellationToken ct) =>
        inner.SaveWatermarkAsync(projectName, tableName, watermark, ct);

    public Task SaveSyncReportAsync(SyncRunReport report, CancellationToken ct) => inner.SaveSyncReportAsync(report, ct);
    public Task SaveInspectionReportAsync(InspectionReport report, CancellationToken ct) => inner.SaveInspectionReportAsync(report, ct);

    public Task<IReadOnlyList<SyncRunReport>> GetRecentSyncReportsAsync(string? tableName, int limit, CancellationToken ct) =>
        inner.GetRecentSyncReportsAsync(tableName, limit, ct);

    public Task<IReadOnlyList<InspectionReport>> GetRecentInspectionReportsAsync(string? tableName, int limit, CancellationToken ct) =>
        inner.GetRecentInspectionReportsAsync(tableName, limit, ct);

    public Task SaveWideTableReportAsync(WideTableRunReport report, CancellationToken ct) => inner.SaveWideTableReportAsync(report, ct);

    public Task<IReadOnlyList<WideTableRunReport>> GetRecentWideTableReportsAsync(string? wideTableName, int limit, CancellationToken ct) =>
        inner.GetRecentWideTableReportsAsync(wideTableName, limit, ct);

    public Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct) =>
        inner.ListCheckpointsAsync(projectName, ct);

    public Task<SyncWatermark?> GetLegacyCheckpointAsync(string projectName, string tableName, CancellationToken ct) =>
        inner.GetLegacyCheckpointAsync(projectName, tableName, ct);

    public Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct) =>
        inner.GetCheckpointAsync(identity, ct);

    public Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy,
        CancellationToken ct) => inner.InitializeCheckpointAsync(identity, checkpoint, importLegacy, ct);

    public Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct) =>
        inner.HasIncompatibleWorkAsync(identity, ct);

    public Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct) =>
        inner.GetOpenBatchesAsync(identity, ct);

    public Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct) =>
        inner.RecordBatchAsync(identity, batch, ct);

    public Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct) =>
        inner.GetPendingAsync(identity, ct);

    public Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
        inner.SaveOperationAsync(identity, operation, ct);

    public Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct) =>
        inner.CommitAsync(identity, commit, ct);

    public Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct) =>
        inner.GetColdCursorAsync(identity, ct);

    public Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct) =>
        inner.SaveColdCursorAsync(identity, nextDay, ct);

    private sealed class TrackedHandle(IAsyncDisposable inner, W1C1RecordingStateStore owner, string key)
        : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0
                ? owner.ReleaseAsync(inner, key)
                : ValueTask.CompletedTask;
    }
}

/// <summary>Collection used to keep the timing-sensitive barrier scenarios from overlapping with the rest of the suite.</summary>
[CollectionDefinition("W1C1-barrier", DisableParallelization = true)]
public sealed class W1C1BarrierCollection
{
}