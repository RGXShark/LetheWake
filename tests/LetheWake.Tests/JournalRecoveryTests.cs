using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class JournalRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-evidence-");
    private readonly LetheWakeConfig _config;
    private readonly TableSyncConfig _table;
    private readonly PipelineIdentity _id;
    private readonly Source _source = new();
    private readonly Sink _sink = new();
    private readonly SqliteStateStore _store;

    public JournalRecoveryTests()
    {
        _config = CreateConfig(Path.Combine(_directory.FullName, "state.db"));
        _table = _config.Tables.Single() with { Initialization = InitializationMode.FromTime, InitialTime = DateTimeOffset.UnixEpoch };
        _config = _config with { Tables = [_table] };
        _id = TablePlan.Create(_config, _table).Identity;
        _store = new SqliteStateStore(_config.StateDbPath);
    }

    public void Dispose()
    {
        TestDatabase.Release(_config.StateDbPath);
        _directory.Delete(true);
    }

    private Task<SyncRunReport> RestartAsync() =>
        new SyncEngineService([_source], _sink, new SqliteStateStore(_config.StateDbPath))
            .RunTableSyncAsync(_config, _table, SyncMode.Incremental, default);

    [Fact]
    public async Task AWriteToTheFormalTableStillInFlightBlocksAllPartitionSwaps()
    {
        _sink.First = new("", "UNKNOWN", null, null, 0, null);
        Assert.False((await RestartAsync()).Succeeded);
        var engine = new SyncEngineService([_source], _sink, _store);
        var manual = await engine.RebuildPartitionAsync(_config, _table, DateOnly.FromDateTime(DateTime.Today), default);
        Assert.Contains("resume_sync_before_repair", manual.ErrorMessage);
        var automatic = await engine.RunInspectionAsync(_config, _table, true, default);
        Assert.Contains("resume_sync_before_repair", automatic.ErrorMessage);
        Assert.Empty(_sink.ReplacedPartitions);
        Assert.Equal(1, _sink.Sends);
        Assert.Single(await _store.GetOpenBatchesAsync(_id, default));
    }

    [Fact]
    public async Task EarlierCommitCountersSurviveAnUnavailableStateEndpoint()
    {
        _sink.First = new("", "Publish Timeout", 1, 0, 100, null);
        Assert.False((await RestartAsync()).Succeeded);
        Assert.False((await RestartAsync()).Succeeded);
        var saved = Assert.Single(await _store.GetOpenBatchesAsync(_id, default));
        Assert.Equal(LoadState.Committed, saved.Receipt!.State);
        Assert.Equal(1, saved.Receipt.LoadedRows);
        _sink.Lookup = new("", "VISIBLE", null, null, 0, null, LoadState.Visible);
        var success = await RestartAsync();
        Assert.True(success.Succeeded, success.ErrorMessage);
        Assert.Equal(1, _sink.Sends);
        Assert.Equal(1, _source.AckCount);
        Assert.Single(_sink.RefreshedMvs);
        Assert.Empty(await _store.GetOpenBatchesAsync(_id, default));
    }

    [Fact]
    public async Task VisibleWithoutCountsPausesUntilHistoryProvesAllRows()
    {
        _sink.First = new("", "VISIBLE", null, null, 0, "lost_response", LoadState.Visible);
        _sink.Lookup = _sink.First;
        Assert.False((await RestartAsync()).Succeeded);
        Assert.False((await RestartAsync()).Succeeded);
        Assert.Empty(_sink.RefreshedMvs);
        Assert.Equal(0, _source.AckCount);
        _sink.Lookup = new("", "VISIBLE", 1, 0, 0, null, LoadState.Visible);
        Assert.True((await RestartAsync()).Succeeded);
        Assert.Single(_sink.RefreshedMvs);
        Assert.Equal(1, _sink.Sends);
        Assert.Equal(1, _source.AckCount);
    }

    [Fact]
    public async Task ContradictoryTerminalStatusDoesNotAuthorizeResend()
    {
        _sink.First = new("", "Publish Timeout", 1, 0, 100, null);
        _sink.Lookup = new("", "ABORTED", 0, 0, 0, null);
        Assert.False((await RestartAsync()).Succeeded);
        Assert.Contains("load_evidence_conflict", (await RestartAsync()).ErrorMessage);
        Assert.False((await RestartAsync()).Succeeded);
        Assert.Equal(1, _sink.Sends);
        Assert.Equal(0, _source.AckCount);
        Assert.Single(await _store.GetOpenBatchesAsync(_id, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldReceiptCannotCommitAChangedOrMissingBatch(bool empty)
    {
        _sink.First = new("", "UNKNOWN", null, null, 0, null);
        Assert.False((await RestartAsync()).Succeeded);
        _sink.Lookup = new("", "Success", 1, 0, 100, null);
        _source.Empty = empty;
        _source.Quantity = 77;
        var report = await RestartAsync();
        Assert.Contains(empty ? "recovery_batches_missing" : "recovery_content_changed", report.ErrorMessage);
        Assert.Equal(DateTimeOffset.UnixEpoch, (await _store.GetCheckpointAsync(_id, default))!.LastUpdateTime);
        Assert.Equal(0, _source.AckCount);
        Assert.Single(await _store.GetOpenBatchesAsync(_id, default));
        Assert.Equal(1, _sink.Sends);
    }

    [Fact]
    public async Task FailedRefreshIsRetriedWithNoNewRows()
    {
        _sink.ThrowRefresh = true;
        Assert.False((await RestartAsync()).Succeeded);
        var pending = Assert.Single(await _store.GetPendingAsync(_id, default));
        Assert.Equal(OperationKind.Refresh, pending.Kind);
        Assert.Equal(1, _source.AckCount);
        _sink.ThrowRefresh = false;
        _source.Empty = true;
        Assert.True((await RestartAsync()).Succeeded);
        Assert.Empty(await _store.GetPendingAsync(_id, default));
        Assert.Single(_sink.RefreshedMvs);
        Assert.Equal(1, _sink.Sends);
        Assert.Equal(1, _source.AckCount);
    }

    [Fact]
    public async Task InFlightRefreshIsNotOverwrittenByTheNextChange()
    {
        _sink.Lagging = true;
        Assert.True((await RestartAsync()).Succeeded);
        Assert.True((await RestartAsync()).Succeeded);
        var job = Assert.Single(await _store.GetPendingAsync(_id, default));
        Assert.True(job.NeedsRefresh);
        Assert.Equal(OperationState.Submitted, job.State);
        Assert.Single(_sink.RefreshedMvs);
        _source.Empty = true;
        _sink.Lagging = false;
        Assert.True((await RestartAsync()).Succeeded);
        Assert.Equal(2, _sink.RefreshedMvs.Count);
        Assert.Empty(await _store.GetPendingAsync(_id, default));
    }

    [Fact]
    public async Task AtomicCommitRollsBackWhenAPendingIdIsAlreadyOwnedByAnotherPipeline()
    {
        await _store.InitializeAsync(default);
        var op = new PendingOperation("same", OperationKind.Refresh, "mv");
        await _store.SaveOperationAsync(_id with { PipelineId = "other" }, op, default);
        var now = DateTimeOffset.UtcNow;
        var commit = new RunCommit(new SyncRunReport(_table.Name, SyncMode.Full, now, now, 1, 1, 1, 1, true),
            new SyncWatermark(now, null, now), [op]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.CommitAsync(_id, commit, default));
        Assert.Null(await _store.GetCheckpointAsync(_id, default));
        Assert.Empty(await _store.GetRecentSyncReportsAsync(null, 10, default));
        Assert.True(await _store.HasIncompatibleWorkAsync(_id, default));
    }

    private sealed class Source : FakeSourceAdapter
    {
        public bool Empty { get; set; }
        public int Quantity { get; set; } = 1;
        public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (Empty) yield break;
            var stamp = DateTimeOffset.UnixEpoch.AddDays(1);
            yield return new RowRecord([1, Quantity, stamp.DateTime, stamp.DateTime], WatermarkTime: stamp);
        }
    }

    private sealed class Sink : FakeDorisSink, IDorisRecovery
    {
        public StreamLoadResult First { get; set; } = new("", "Success", 1, 0, 100, null);
        public StreamLoadResult Lookup { get; set; } = new("", "UNKNOWN", null, null, 0, null);
        public int Sends { get; private set; }
        public bool ThrowRefresh { get; set; }
        public bool Lagging { get; set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporary, CancellationToken ct)
        {
            Sends++;
            return Task.FromResult(First with { Label = label });
        }

        public Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct) =>
            Task.FromResult(Lookup with { Label = label });

        public override Task RefreshMaterializedViewsAsync(DorisSinkConfig sink, IReadOnlyList<string> materializedViews,
            CancellationToken ct) => ThrowRefresh ? throw new IOException("offline")
                : base.RefreshMaterializedViewsAsync(sink, materializedViews, ct);

        public override Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(DorisSinkConfig sink, CancellationToken ct) =>
            Lagging ? Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>([]) : base.ListMaterializedViewsAsync(sink, ct);
    }
}
