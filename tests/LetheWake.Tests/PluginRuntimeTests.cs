using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using LetheWake.PluginHost;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LetheWake.Tests;

public sealed class PluginRuntimeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("lw-bindings-");
    private readonly Input _source = new();
    private readonly Target _target = new();
    private readonly SqliteStateStore _store;
    private readonly LetheWakeConfig _config;
    private readonly TableSyncConfig _table;
    private readonly PipelineIdentity _id;

    private const string Document = """
        {
          "formatVersion":2, "ProjectName":"source-a", "StateDbPath":"runtime.db",
          "Connections":{
            "in":{"Role":"source","ProviderId":"test.input","InstanceId":"shared","Options":{"Path":"input.ndjson"}},
            "out":{"Role":"sink","ProviderId":"test.output","InstanceId":"one","Options":{"Directory":"target"}}
          },
          "Pipelines":[{"Name":"sample","PipelineId":"sample-1","Source":"in","SourceTable":"orders",
            "Target":"out","TargetTable":"out_orders","PrimaryKeys":["id"],"Strategy":"orderedSequence"}]
        }
        """;

    public PluginRuntimeTests()
    {
        _config = Parse(Document);
        _table = Assert.Single(_config.Tables);
        _id = TablePlan.Create(_config, _table).Identity;
        _store = new SqliteStateStore(_config.StateDbPath);
    }

    private LetheWakeConfig Parse(string json) => ConfigDocument.Parse(json, Path.Combine(_dir.FullName, "plan.json"));
    private SyncEngineService Engine(string digest = "abc") => new(new Registry(_source, _target, digest), _store);

    [Fact]
    public async Task PhysicalIdentitySurvivesAliasesAndBudgetsButNotSemanticChanges()
    {
        Assert.Equal(Path.Combine(_dir.FullName, "runtime.db"), _config.StateDbPath);
        Assert.Equal(Path.Combine(_dir.FullName, "input.ndjson"), _config.Connections["in"].Options.GetProperty("Path").GetString());
        var a = TablePlan.Create(_config, _table);
        var b = TablePlan.Create(_config, _table with { Name = "friendly", BatchRowCount = 1, Parallelism = 2 });
        Assert.Equal(a.MappingHash, b.MappingHash);
        Assert.Equal(a.TargetKey, b.TargetKey);
        var replacement = Parse(Document.Replace("test.output", "another.output"));
        var other = TablePlan.Create(replacement, replacement.Tables.Single());
        Assert.Equal(a.TargetKey, other.TargetKey);
        Assert.NotEqual(a.MappingHash, other.MappingHash);
        var moved = Parse(Document.Replace("input.ndjson", "other.ndjson"));
        Assert.NotEqual(a.MappingHash, TablePlan.Create(moved, moved.Tables.Single()).MappingHash);
        await _store.InitializeAsync(default);
        await using var held = await _store.TryAcquireTableLockAsync("target", other.TargetKey, default);
        var blocked = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.Equal("target_busy", blocked.ErrorMessage);
        Assert.Equal(0, _source.Opens);
    }

    [Fact]
    public void ExternalAndOfficialConnectorToSamePhysicalDatabaseShareOneLock()
    {
        var official = Parse(Document.Replace("test.output", BuiltInIds.Doris)
            .Replace("\"Directory\":\"target\"", "\"Database\":\"ods\""));
        var external = Parse(Document.Replace("\"Directory\":\"target\"", "\"Database\":\"ODS\""));
        var officialPlan = TablePlan.Create(official, official.Tables.Single());
        var externalPlan = TablePlan.Create(external, external.Tables.Single());
        Assert.Equal(officialPlan.TargetKey, externalPlan.TargetKey);
        Assert.NotEqual(officialPlan.MappingHash, externalPlan.MappingHash);
    }

    [Fact]
    public void MissingVersionMixedModelsAndInlineSecretsNeverFallBackToOracle()
    {
        Assert.Throws<InvalidDataException>(() => Parse(Document.Replace("\"formatVersion\":2,", "")));
        Assert.Throws<InvalidDataException>(() => Parse(Document.Replace("\"formatVersion\":2", "\"formatVersion\":99")));
        Assert.Throws<InvalidDataException>(() => Parse(Document.Replace("\"Connections\":", "\"Sources\":{},\"Connections\":")));
        Assert.Throws<InvalidDataException>(() => Parse(Document.Replace("\"Path\":", "\"extra\":{\"Password\":\"not-a-credential\"},\"Path\":")));
        Assert.Throws<InvalidDataException>(() => Parse(Document.Replace("\"Path\":", "\"PathEnv\":\"ORDER_PATH\",\"Path\":")));
        Assert.Throws<InvalidDataException>(() => Parse(Document.Replace("\"Path\":", "\"SchemaEnv\":\"SOURCE_SCHEMA\",\"Path\":")));
        Assert.Throws<InvalidDataException>(() => ConfigDocument.Parse(Document, null));
    }

    [Fact]
    public async Task CustomStrategyIsSelectedByTheDeclaredSourceCapability()
    {
        var config = Parse(Document.Replace("orderedSequence", "strategy.changes"));
        var table = config.Tables.Single();
        var absent = await Engine().RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.False(absent.Succeeded);
        Assert.Equal(0, _source.Opens);
        _source.Custom = true;
        var result = await Engine().RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("strategy.changes", _source.LastStrategy);
        Assert.NotEqual(_id.MappingHash, TablePlan.Create(config, table).MappingHash);
    }

    [Fact]
    public async Task ReadOnlyProviderAllowsPlanningAndPreviewButCannotOpenTheDestination()
    {
        _target.ReadOnly = true;
        var registry = new Registry(_source, _target, "abc");
        new HostConfiguration(_config).Validate(registry);
        var engine = new SyncEngineService(registry, _store);
        var preview = await engine.PreviewTableAsync(_config, _table, 4, default);
        Assert.Equal(2, preview.Rows.Count);
        Assert.False((await engine.RunTableSyncAsync(_config, _table, SyncMode.Full, default)).Succeeded);
        Assert.Equal(0, _target.Opens);
        Assert.Equal(0, _target.Writes);
    }

    [Fact]
    public async Task MissingEndMarkerOrUnsupportedPairNeverCommits()
    {
        _source.Mutable = true;
        var registry = new Registry(_source, _target, "abc");
        Assert.False(PlanCompiler.Actions(_config, _table, registry).Single(x => x.Action == "sync-full").Allowed);
        var denied = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.Contains("plugin_capability_unsupported", denied.ErrorMessage);
        Assert.Equal(0, _source.Opens);
        _source.Mutable = false;
        _source.Abort = true;
        var interrupted = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.Contains("source_range_incomplete", interrupted.ErrorMessage);
        Assert.Null(await _store.GetCheckpointAsync(_id, default));
        Assert.Equal(0, _target.Writes);
        Assert.Equal(_source.Opens, _source.Disposals);
        Assert.Equal(_target.Opens, _target.Disposals);
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("missing-count")]
    public async Task ResumeRequiresSamePackageRangeAndBatches(string failure)
    {
        _target.Failure = failure;
        var failed = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.False(failed.Succeeded);
        var batch = Assert.Single(await _store.GetOpenBatchesAsync(_id, default));
        Assert.Equal("offset:v1:2", batch.Through);
        Assert.NotNull(batch.Binding);
        Assert.Null(await _store.GetCheckpointAsync(_id, default));
        var prior = Assert.Single(await _store.ListOpenWorkAsync(_config.ProjectName, default));
        Assert.Equal(_id.MappingHash, prior.MappingHash);
        Assert.Equal(batch.Label, prior.Label);
        _target.Failure = null;
        var changed = await Engine("patched").RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.Equal("recovery_binding_mismatch", changed.ErrorMessage);
        var adjusted = await Engine().RunTableSyncAsync(_config, _table with { BatchRowCount = 2 }, SyncMode.Full, default);
        Assert.Equal("recovery_binding_mismatch", adjusted.ErrorMessage);
        Assert.Equal(0, _target.Queries);
        Assert.Equal(1, _target.Writes);

        var recovered = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(0, recovered.BatchesSent);
        Assert.Equal(2, recovered.RowsLoaded);
        Assert.Equal(1, _target.Queries);
        Assert.Equal(1, _target.Writes);
        Assert.Empty(await _store.ListOpenWorkAsync(_config.ProjectName, default));
        var empty = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Incremental, default);
        Assert.True(empty.Succeeded, empty.ErrorMessage);
        Assert.Equal(0, empty.RowsRead);
        Assert.Equal("offset:v1:2", (await _store.GetCheckpointAsync(_id, default))!.Position);
        Assert.Equal(_target.Opens, _target.Disposals);
    }

    [Fact]
    public async Task UnknownReceiptVersionBlocksBeforeAcknowledgementOrLookup()
    {
        await _store.InitializeAsync(default);
        var batch = new TransferBatch("x", "1", SyncMode.Full, "s", 0, "d", 2, null, null, BatchStage.Dispatched)
        {
            FormatVersion = 42
        };
        await _store.RecordBatchAsync(_id, batch, default);
        var result = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.Equal("recovery_format_unsupported", result.ErrorMessage);
        Assert.Equal(0, _target.Queries + _target.Writes);
        Assert.NotEmpty(await _store.ListOpenWorkAsync(_config.ProjectName, default));
    }

    [Fact]
    public async Task ExternalErrorsDoNotDiscloseDriverTextInHistory()
    {
        _target.Failure = "private-data";
        var failed = await Engine().RunTableSyncAsync(_config, _table, SyncMode.Full, default);
        Assert.False(failed.Succeeded);
        Assert.Equal("plugin_execution_failed", failed.ErrorMessage);
        var stored = Assert.Single(await _store.GetRecentSyncReportsAsync(null, 10, default));
        Assert.Equal(failed.ErrorMessage, stored.ErrorMessage);
        Assert.Null(await _store.GetCheckpointAsync(_id, default));
        Assert.Single(await _store.ListOpenWorkAsync(_config.ProjectName, default));
    }

    [Fact]
    public async Task TypedDialectUsesHostWritersAndValidatesNames()
    {
        await Engine().DescribeTableAsync(_config, _table, default);
        var renderer = Assert.IsAssignableFrom<IReadDialect>(_source.Dialect);
        var range = new NumericRangeSplit("a", "id", 10, 20);
        foreach (var kind in new[] { SourceKind.Oracle, SourceKind.MySql })
        {
            var query = renderer.Select(kind, "shop", "orders", ["id"], range);
            Assert.Equal(2, query.Parameters.Count);
            Assert.Throws<NameGuardException>(() => renderer.Select(kind, "shop", "not a name", ["id"], range));
        }
    }

    [Fact]
    public async Task ManualReviewCannotRetireAnUnknownOperationVersion()
    {
        await _store.InitializeAsync(default);
        var manual = new PendingOperation("manual", OperationKind.Script, "view", OperationState.Manual)
        {
            FormatVersion = 2
        };
        await _store.SaveOperationAsync(_id, manual, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ManualScriptReview.ConfirmAppliedAsync(_store, _config, _table, manual.Id, _id.MappingHash, true, default));
        Assert.Equal("recovery_format_unsupported", error.Message);
        Assert.Single(await _store.ListOpenWorkAsync(_config.ProjectName, default));
    }

    [Fact]
    public void RemovingActiveSelectionRequiresRestartButDoesNotLoadNewCode()
    {
        var path = Path.Combine(_dir.FullName, "enabled.json");
        File.WriteAllText(path, """{"packages":[]}""");
        using var external = PluginCatalog.Load(_dir.FullName);
        using var registry = ConnectorRegistry.Create([], null, external);
        Assert.False(registry.RestartRequired);
        File.WriteAllText(path, """{ "packages" : [ ] }""");
        Assert.False(registry.RestartRequired);
        File.Delete(path);
        Assert.True(registry.RestartRequired);
    }

    public void Dispose()
    {
        TestDatabase.Release(_config.StateDbPath);
        _dir.Delete(true);
    }

    private sealed class Registry(Input source, Target target, string hash) : IConnectorRegistry
    {
        public IReadOnlyList<PluginEntry> Entries { get; } =
            [new(source, "test.source", "1.0.0", hash), new(target, "test.sink", "1.0.0", "def")];
        public IReadOnlyList<PluginDiagnostic> Diagnostics => [];
        public string CatalogVersion => "test";
        public void Dispose() { }
    }

    private sealed class Input : ISourceConnector, ISourceSession
    {
        public int Opens, Disposals;
        public IReadDialect? Dialect;
        public bool Mutable, Abort, Custom;
        public string? LastStrategy;
        public ProviderDescriptor Descriptor => new("test.input", "source", 1, 1,
            Mutable ? ["describe", "full", "orderedSequence"] :
                ["describe", "preview", "full", "appendOnly", Custom ? "strategy.changes" : "orderedSequence"],
            [new("Path", "path", "路径", "Path", true)]);
        public ISourceSession Open(PluginConnection connection)
        {
            Opens++;
            Dialect = connection.ReadDialect;
            return this;
        }
        public Task TestConnectionAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<TableSchema> DescribeAsync(string table, CancellationToken ct) => Task.FromResult(
            new TableSchema(null, table, [new ColumnSchema("id", CanonicalType.Int64, "long", false, IsPrimaryKey: true)], ""));
        public Task<string?> CaptureAsync(string table, CancellationToken ct) => Task.FromResult<string?>("offset:v1:2");
        public async IAsyncEnumerable<SourceItem> ReadAsync(string table, SourceRange range, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            LastStrategy = range.Strategy;
            if (range.After == null)
            {
                yield return new SourceItem(new RowRecord([1L]));
                yield return new SourceItem(new RowRecord([2L]));
            }
            if (!Abort) yield return new SourceItem(null, true);
        }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    private sealed class Target : ISinkConnector, IWriteSession
    {
        public int Opens, Disposals, Writes, Queries;
        public string? Failure;
        public bool ReadOnly;
        public ProviderDescriptor Descriptor => new("test.output", "sink", 1, 1,
            ReadOnly ? [] : ["write", "verify", "appendOnly"], [new("Directory", "directory", "目录", "Folder", true)]);
        public IWriteSession Open(PluginConnection connection) { Opens++; return this; }
        public Task TestConnectionAsync(CancellationToken ct) => Task.CompletedTask;
        public IBatchEncoder CreateEncoder(IReadOnlyList<string> columns) => new Encoder();
        public Task<WriteReceipt> WriteAsync(WriteRequest request, CancellationToken ct)
        {
            Writes++;
            Assert.Equal(request.ExpectedRows, (long)request.Payload.Length);
            if (Failure == "lost") throw new IOException("lost_after_send");
            if (Failure == "private-data") throw new IOException("fake private driver details must never be logged");
            return Task.FromResult(new WriteReceipt(request.Label, request.TargetTable,
                LoadState.Visible, Failure == "missing-count" ? null : 2, 0));
        }
        public Task<WriteReceipt> QueryAsync(string targetTable, string label, CancellationToken ct)
        {
            Queries++;
            return Task.FromResult(new WriteReceipt(label, targetTable, LoadState.Visible, 2, 0));
        }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    private sealed class Encoder : IBatchEncoder
    {
        private int _count;
        public int WrittenBytes => _count;
        public void AppendRow(RowRecord row) => _count++;
        public IEncodedBatch Detach()
        {
            var result = new Bytes(new byte[_count]);
            _count = 0;
            return result;
        }
        public void Dispose() { }
    }

    private sealed class Bytes(byte[] buffer) : IEncodedBatch
    {
        public ReadOnlyMemory<byte> Memory => buffer;
        public void Dispose() { }
    }
}
