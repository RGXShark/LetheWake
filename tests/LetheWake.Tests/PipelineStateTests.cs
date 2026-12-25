using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class PipelineStateTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-migration-");
    private readonly LetheWakeConfig _config;
    private readonly SqliteStateStore _store;
    private readonly TableSyncConfig _table;
    private readonly FakeDorisSink _sink = new();
    private readonly FakeSourceAdapter _source = new();

    [Fact]
    public void NewInstallationStartsWithReadOnlyInspections()
    {
        Assert.False(new LetheWakeConfig().Inspection.AutoHealOnMismatch);
    }

    public PipelineStateTests()
    {
        _config = CreateConfig(Path.Combine(_directory.FullName, "state.db"));
        _table = _config.Tables[0] with { PipelineId = "orders-01" };
        _config = _config with { Tables = [_table] };
        _store = new SqliteStateStore(_config.StateDbPath);
    }

    public void Dispose()
    {
        TestDatabase.Release(_config.StateDbPath);
        _directory.Delete(true);
    }

    private TablePlan Plan(TableSyncConfig table) => TablePlan.Create(_config, table);
    private Task<SyncRunReport> Run(TableSyncConfig table, SyncMode mode = SyncMode.Incremental,
        FakeSourceAdapter? source = null) =>
        Run(_config, table, mode, source);

    private Task<SyncRunReport> Run(LetheWakeConfig config, TableSyncConfig table, SyncMode mode = SyncMode.Incremental,
        FakeSourceAdapter? source = null) =>
        new SyncEngineService([source ?? _source], _sink, _store).RunTableSyncAsync(config, table, mode, default);

    [Fact]
    public async Task NewOrRetargetedPipelineNeverInheritsTheOldProgress()
    {
        var initial = await Run(_table);
        Assert.False(initial.Succeeded);
        Assert.Contains("initialization_required", initial.ErrorMessage);
        Assert.Empty(_sink.StreamLoads);
        Assert.True((await Run(_table, SyncMode.Full)).Succeeded);
        var old = await _store.GetCheckpointAsync(Plan(_table).Identity, default);
        Assert.NotNull(old);
        var target = _table with { TargetTable = "empty_new_table" };
        Assert.Contains("initialization_required", (await Run(_config with { Tables = [target] }, target)).ErrorMessage);
        Assert.Null(await _store.GetCheckpointAsync(Plan(target).Identity, default));
        Assert.Equal(old, await _store.GetCheckpointAsync(Plan(_table).Identity, default));
        var renamed = _table with { Name = "new_name", Parallelism = 1, BatchRowCount = 4 };
        Assert.Equal(Plan(_table).MappingHash, Plan(renamed).MappingHash);
        Assert.True((await Run(_config with { Tables = [renamed] }, renamed)).Succeeded);
        Assert.Equal(99L, (await _store.GetCheckpointAsync(Plan(renamed).Identity, default))!.LastSequence);
    }

    [Fact]
    public void MappingChangesOnPhysicalOrProjectionChangeOnly()
    {
        var plan = Plan(_table);
        Assert.NotEqual(plan.MappingHash, Plan(_table with { PrimaryKeys = ["QTY"] }).MappingHash);
        Assert.NotEqual(plan.MappingHash, Plan(_table with { Columns = ["ORDER_ID"] }).MappingHash);
        Assert.NotEqual(plan.MappingHash, Plan(_table with { SourceTable = "OTHER" }).MappingHash);
        Assert.NotEqual(plan.MappingHash, TablePlan.Create(_config with
        {
            Doris = _config.Doris with { ClusterId = "other" }
        }, _table).MappingHash);
        var source = _config.Sources[_table.SourceName];
        TablePlan WithSource(string endpoint, string user, string? schema = "MES") => TablePlan.Create(_config with
        {
            Sources = new() { [_table.SourceName] = source with { ConnectionString = $"Data Source={endpoint};User ID={user}" } }
        }, _table with { SourceSchema = schema });
        Assert.Equal(WithSource("alpha", "one").MappingHash, WithSource("alpha", "two").MappingHash);
        Assert.NotEqual(WithSource("alpha", "one", null).MappingHash, WithSource("alpha", "two", null).MappingHash);
        Assert.NotEqual(WithSource("alpha", "one").MappingHash, WithSource("beta", "one").MappingHash);
    }

    [Fact]
    public async Task LegacyRequiresAttestedMappingAndSurvivesRollback()
    {
        await _store.InitializeAsync(default);
        var legacy = new SyncWatermark(DateTimeOffset.UtcNow.AddDays(-5), null, DateTimeOffset.UtcNow);
        await _store.SaveWatermarkAsync(_config.ProjectName, _table.Name, legacy, default);
        await _store.SaveWatermarkAsync(_config.ProjectName, "removed_table", legacy, default);
        await _store.SaveWatermarkAsync("other_project", "unrelated", legacy, default);
        var original = await _store.ListCheckpointsAsync(_config.ProjectName, default);
        Assert.Equal(2, original.Count);
        Assert.All(original, item => Assert.Null(item.PipelineId));
        var file = _config.StateDbPath;
        TestDatabase.Release(_config.StateDbPath);
        File.Copy(file, file + ".backup");
        Assert.Contains("initialization_required", (await Run(_table)).ErrorMessage);
        var wrong = _table with { LegacyMappingHash = "wrong" };
        Assert.Contains("legacy_mapping_mismatch", (await Run(_config with { Tables = [wrong] }, wrong)).ErrorMessage);
        var approved = _table with { LegacyMappingHash = Plan(_table).MappingHash };
        var approvedConfig = _config with { Tables = [approved] };
        var source = new EmptySource();
        Assert.True((await Run(approvedConfig, approved, source: source)).Succeeded);
        Assert.Equal(legacy.LastUpdateTime, source.LastRead?.LastUpdateTime);
        await _store.InitializeAsync(default);
        Assert.True((await Run(approvedConfig, approved, source: source)).Succeeded);
        Assert.Equal(legacy, await _store.GetLegacyCheckpointAsync(_config.ProjectName, _table.Name, default));
        var inventory = await _store.ListCheckpointsAsync(_config.ProjectName, default);
        Assert.Equal("removed_table", Assert.Single(inventory, x => x.PipelineId is null).Name);
        Assert.Equal(Plan(_table).MappingHash, Assert.Single(inventory, x => x.PipelineId == _table.PipelineId).MappingHash);
        var duplicate = approved with { PipelineId = "another-pipeline" };
        Assert.Equal("legacy_already_imported", (await Run(_config with { Tables = [duplicate] }, duplicate)).ErrorMessage);
        Assert.Null(await _store.GetCheckpointAsync(Plan(duplicate).Identity, default));
        TestDatabase.Release(_config.StateDbPath);
        File.Copy(file + ".backup", file, overwrite: true);
        var restored = new SqliteStateStore(file);
        await restored.InitializeAsync(default);
        Assert.Null(await restored.GetCheckpointAsync(Plan(_table).Identity, default));
        Assert.Equal(legacy, await restored.GetLegacyCheckpointAsync(_config.ProjectName, _table.Name, default));
    }

    [Fact]
    public async Task EmptyInitialScanPersistsBoundaryAndSubsequentIncrementalUsesIt()
    {
        var source = new EmptySource();
        var full = await Run(_table, SyncMode.Full, source);
        Assert.True(full.Succeeded, full.ErrorMessage);
        Assert.Empty(_sink.StreamLoads);
        var inc = await Run(_table, source: source);
        Assert.True(inc.Succeeded, inc.ErrorMessage);
        Assert.Equal(source.Time, source.LastRead!.LastUpdateTime);
    }

    [Fact]
    public async Task FullScanUsesClockBeforeFirstReadEvenWhenALaterShardAdvances()
    {
        var source = new EmptySource { EmitLateRow = true };
        var full = await Run(_table, SyncMode.Full, source);
        Assert.True(full.Succeeded, full.ErrorMessage);
        Assert.True((await Run(_table, source: source)).Succeeded);
        Assert.Equal(source.Time, source.LastRead!.LastUpdateTime);
        Assert.Equal(1, source.Captures);
    }

    [Theory]
    [InlineData(InitializationMode.FromTime)]
    [InlineData(InitializationMode.FromNow)]
    public async Task ExplicitStartIsCapturedOnce(InitializationMode start)
    {
        var source = new EmptySource();
        var table = _table with { Initialization = start, InitialTime = source.Time.AddDays(-1) };
        var config = _config with { Tables = [table] };
        Assert.True((await Run(config, table, source: source)).Succeeded);
        Assert.True((await Run(config, table, source: source)).Succeeded);
        Assert.Equal(start == InitializationMode.FromNow ? source.Time : table.InitialTime, source.LastRead!.LastUpdateTime);
        Assert.Equal(source.LastRead.LastUpdateTime!.Value.DateTime,
            LetheWake.Core.Translation.SourceReadWindow.Since(table, source.LastRead));
        Assert.Equal(start == InitializationMode.FromNow ? 1 : 0, source.Captures);
    }

    [Fact]
    public async Task ExcessiveResourceDemandReleasesThePhysicalTarget()
    {
        var tiny = _config with { Limits = new ResourceLimits { BufferBudgetMiB = 1 } };
        var result = await new SyncEngineService([_source], _sink, _store).RunTableSyncAsync(tiny, _table, SyncMode.Full, default);
        Assert.Contains("budget_exceeded", result.ErrorMessage);
        Assert.True((await Run(_table, SyncMode.Full)).Succeeded);
    }

    [Fact]
    public async Task UnpartitionedDimensionIsExplicitlySkipped()
    {
        var report = await new SyncEngineService([_source], _sink, _store)
            .RunInspectionAsync(_config, _table with { PartitionColumn = null }, true, default);
        Assert.True(report.Skipped);
        Assert.True(Assert.Single(await _store.GetRecentInspectionReportsAsync(_table.Name, 1, default)).Skipped);
        Assert.Empty(_sink.StreamLoads);
    }

    private sealed class EmptySource : FakeSourceAdapter, ISourceBoundary
    {
        public DateTimeOffset Time { get; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public int Captures { get; private set; }
        public bool EmitLateRow { get; init; }
        public SyncWatermark? LastRead { get; private set; }

        public Task<SyncWatermark> CaptureBoundaryAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct)
        {
            Captures++;
            return Task.FromResult(new SyncWatermark(Time, null, Time));
        }

        public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            Assert.Equal(1, Captures);
            await Task.Yield();
            if (EmitLateRow && split.SplitId == "s1")
                yield return new RowRecord([7L, 10m, Time.Date, Time.DateTime.AddHours(1)], WatermarkTime: Time.AddHours(1));
        }

        public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            LastRead = watermark;
            await Task.Yield();
            yield break;
        }
    }
}
