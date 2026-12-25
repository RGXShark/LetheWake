using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08-Q independent W1-01 end-to-end: real SyncEngineService + real temporary SqliteStateStore + fake
/// source/sink, through the ExecutionSnapshot trusted entry. Same-source run commits versioned evidence
/// whose identity is exactly the snapshot binding (no mixed legacy identity/target).
/// </summary>
public sealed class W1QEngineEndToEndTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1q-e2e-");
    private readonly LetheWakeConfig _config;
    private readonly TableSyncConfig _table;
    private readonly PipelineIdentity _identity;
    private readonly SqliteStateStore _store;

    public W1QEngineEndToEndTests()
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
    public async Task W1Q01_EngineRealSqlite_SameSourceSnapshot_EndToEndCommitsVersionedEvidence()
    {
        var snapshot = ExecutionSnapshot.Create(_config);
        var binding = snapshot.Bind(0);
        Assert.Equal(binding.Identity, _identity);
        Assert.True(binding.Check(ExecutionBindingReference.FromIdentity(binding.Identity, binding.ExpectedTarget)).IsSame);

        var source = new FakeSourceAdapter();
        var sink = new FakeDorisSink();
        var engine = new SyncEngineService([source], sink, new SqliteStateStore(_config.StateDbPath));

        var report = await engine.RunTableSyncAsync(_config, _table, SyncMode.Incremental, default);
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(1, report.BatchesSent);
        Assert.Equal(2, report.RowsLoaded);

        var committer = Assert.IsAssignableFrom<IBatchEvidenceCommitter>(_store);
        var evidence = await ((IBatchEvidenceStore)_store)
            .ListByPipelineAsync(_config.ProjectName, _identity.PipelineId, default);
        var row = Assert.Single(evidence);
        Assert.Equal(binding.MappingHash, row.MappingHash);
        Assert.Equal(binding.TargetKey, row.TargetKey);
        Assert.Equal(binding.ExpectedTarget.TargetInstance, row.TargetInstance);
        Assert.Equal(binding.ExpectedTarget.TargetDatabase, row.TargetDatabase);
        Assert.Equal(binding.ExpectedTarget.TargetTable, row.TargetTable);

        var state = await committer.ReadStateAsync(binding.Stream(row.Label), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(2, state.Evidence.Rows!.LoadedRows);

        var checkpoint = await _store.GetCheckpointAsync(binding.Identity, default);
        Assert.NotNull(checkpoint);
        Assert.Equal(99L, checkpoint!.LastSequence);
        Assert.Empty(await _store.GetOpenBatchesAsync(binding.Identity, default));
    }
}