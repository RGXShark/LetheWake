using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// P3.2 end-to-end proof of the real chain:
/// SyncEngineService → ExecutionSnapshot/ExecutionPlanBinding → TransferPipeline → RecoveryCoordinationService
/// → SqliteStateStore (IBatchEvidenceCommitter) → EvidenceVersion/watermark gate. Real SQLite, real engine.
/// </summary>
public sealed class W1C2EndToEndTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1c2-e2e-");
    private readonly LetheWakeConfig _config;
    private readonly TableSyncConfig _table;
    private readonly PipelineIdentity _identity;
    private readonly SqliteStateStore _store;

    public W1C2EndToEndTests()
    {
        _config = CreateConfig(Path.Combine(_directory.FullName, "state.db"));
        _table = _config.Tables.Single() with
        {
            Initialization = InitializationMode.FromTime,
            InitialTime = DateTimeOffset.UnixEpoch
        };
        _config = _config with { Tables = [_table] };
        _identity = TablePlan.Create(_config, _table).Identity;
        _store = new SqliteStateStore(_config.StateDbPath);
    }

    public void Dispose()
    {
        TestDatabase.Release(_config.StateDbPath);
        _directory.Delete(true);
    }

    [Fact]
    public async Task EngineSqliteEndToEnd_CoordinatorCommitsEvidenceAndWatermarkGatePasses()
    {
        var source = new FakeSourceAdapter();
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([source], sink, new SqliteStateStore(_config.StateDbPath));

        var report = await engine.RunTableSyncAsync(_config, _table, SyncMode.Incremental, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(1, report.BatchesSent);
        Assert.Equal(2, report.RowsLoaded);

        // The versioned evidence really landed in the SQLite atomic committer (coordinator is the writer).
        var committer = Assert.IsAssignableFrom<IBatchEvidenceCommitter>(_store);
        var evidence = await ((IBatchEvidenceStore)_store)
            .ListByPipelineAsync(_config.ProjectName, _identity.PipelineId, default);
        var row = Assert.Single(evidence);
        var stream = BatchEvidenceStream.For(_identity, row.Label);
        var state = await committer.ReadStateAsync(stream, default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(1, state.Evidence.Attempt);
        Assert.Equal(BatchEvidenceStage.Observed, state.Evidence.Stage); // raw observation; adjudicated Verified by data
        Assert.Equal("Success", state.Evidence.RemoteState);
        Assert.Equal(2, state.Evidence.Rows!.LoadedRows);
        Assert.Equal(0, state.Evidence.Rows.FilteredRows);

        // The ledger gate passed on that evidence: watermark committed and all batches closed.
        var checkpoint = await _store.GetCheckpointAsync(_identity, default);
        Assert.NotNull(checkpoint);
        Assert.Equal(99L, checkpoint!.LastSequence);
        Assert.Empty(await _store.GetOpenBatchesAsync(_identity, default));
    }

    [Fact]
    public async Task EngineSqliteEndToEnd_RestartAfterPublishTimeout_RechecksSinkOnce_ThenSkipsResendAndSucceeds()
    {
        var source = new RestartSource();
        var sink = new RestartSink();
        var firstEngine = new SyncEngineService([source], sink, new SqliteStateStore(_config.StateDbPath));

        var failed = await firstEngine.RunTableSyncAsync(_config, _table, SyncMode.Incremental, default);
        Assert.False(failed.Succeeded);
        var open = Assert.Single(await _store.GetOpenBatchesAsync(_identity, default));
        var label = open.Label;

        // A real read-only lookup now proves the batch: the restart must recheck via the actual sink,
        // promote the evidence-verified batch, skip the resend and only then commit the watermark.
        sink.Lookup = new StreamLoadResult("", "VISIBLE", 1, 0, 0, null, LoadState.Visible);
        var secondEngine = new SyncEngineService([source], sink, new SqliteStateStore(_config.StateDbPath));
        var recovered = await secondEngine.RunTableSyncAsync(_config, _table, SyncMode.Incremental, default);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(1, sink.Sends);   // never re-sent the ambiguous original attempt
        Assert.Equal(1, sink.Queries); // exactly one read-only recheck through the real sink
        Assert.Empty(await _store.GetOpenBatchesAsync(_identity, default));

        var committer = Assert.IsAssignableFrom<IBatchEvidenceCommitter>(_store);
        var state = await committer.ReadStateAsync(BatchEvidenceStream.For(_identity, label), default);
        Assert.NotNull(state);
        Assert.Equal(2, state!.Version); // publish-timeout observation + recheck observation (append-only)
        Assert.True(state.Version > 1);
        Assert.NotNull(await _store.GetCheckpointAsync(_identity, default));
        Assert.Empty(await _store.GetPendingAsync(_identity, default));
    }

    private sealed class RestartSource : FakeSourceAdapter
    {
        public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var stamp = DateTimeOffset.UnixEpoch.AddDays(1);
            yield return new RowRecord([1, 1, stamp.DateTime, stamp.DateTime], WatermarkTime: stamp);
        }
    }

    private sealed class RestartSink : FakeDorisSink, IDorisRecovery
    {
        public StreamLoadResult First { get; set; } = new("", "Publish Timeout", 1, 0, 100, null);
        public StreamLoadResult Lookup { get; set; } = new("", "UNKNOWN", null, null, 0, null);
        public int Sends { get; private set; }
        public int Queries { get; private set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporary, CancellationToken ct)
        {
            Sends++;
            return Task.FromResult(First with { Label = label });
        }

        public Task<StreamLoadResult> QueryLoadAsync(DorisSinkConfig sink, string label, CancellationToken ct)
        {
            Queries++;
            return Task.FromResult(Lookup with { Label = label });
        }
    }
}