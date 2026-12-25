using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class W5ReplicaTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("lw5-");
    private readonly Reader _reader = new();
    private readonly Target _target = new();
    private readonly LetheWakeConfig _config;
    private readonly TableSyncConfig _table;
    private readonly ReplicaService _service;

    public W5ReplicaTests()
    {
        _config = CreateConfig(Path.Combine(_dir.FullName, "state.db"));
        _table = _config.Tables.Single() with
        {
            Columns = ["ORDER_ID"], BatchRowCount = 1, IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_UNIT"
        };
        _service = new(_reader, _target);
    }

    public void Dispose() => _dir.Delete(true);
    private Task<ReplicaResult> Run(string action, string parent = "none", string? id = null, bool empty = false) =>
        _service.RunAsync(_config, _table, action, id, parent, empty, default);

    [Fact]
    public async Task DisposableShadowNeverChangesOriginalOrAcknowledgesSharedMlog()
    {
        var initial = await Run("rebuild");
        var a = initial.Receipt!.Generation;
        Assert.Equal("none", (await Run("status")).Active);
        await Run("publish", id: a);
        _reader.Keys = [2, 3];
        var changes = await Run("refresh", a);
        var b = changes.Receipt!.Generation;
        Assert.Equal(1, changes.Receipt.Upserts);
        Assert.Equal(1, changes.Receipt.Deletes);
        Assert.Equal(a, (await Run("status")).Active);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("publish", id: b));
        await Run("publish", a, b);
        Assert.Equal(0, (await Run("refresh", b)).Receipt!.Batches);
        await Run("rollback", b, a);
        Assert.Equal(a, (await Run("status")).Active);
        Assert.Equal(0, _reader.AckCount);
        Assert.All(_target.Data.Keys, name => Assert.StartsWith("lw5_", name));
        Assert.False(File.Exists(_config.StateDbPath));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    public async Task PartialOrUnverifiedBuildCannotBePublished(string problem)
    {
        _reader.Keys = problem == "duplicate" ? [1, 1] : [1, 2];
        _target.Fault = problem;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("rebuild"));
        Assert.Equal("none", (await Run("status")).Active);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MutationBetweenBuildAndPublicationIsRejected()
    {
        var r = await Run("rebuild");
        _target.Data.Single().Value.Add(99);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("publish", id: r.Receipt!.Generation));
        Assert.Null(_target.Active);
    }

    [Fact]
    public async Task EmptyPublicationRequiresSeparateConfirmation()
    {
        _reader.Keys = [];
        var empty = await Run("rebuild");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("publish", id: empty.Receipt!.Generation));
        await Run("publish", id: empty.Receipt!.Generation, empty: true);
        Assert.NotNull(_target.Active);
    }

    [Fact]
    public async Task BrowserCatalogReopensAfterRestartAndOnlyOffersValidTransitions()
    {
        var initial = await Run("rebuild");
        var a = initial.Receipt!.Generation;
        await Run("publish", id: a);
        var b = (await Run("refresh", a)).Receipt!;
        var service = new ReplicaService(_reader, _target);
        var waiting = await service.CatalogAsync(_config, _table, default);
        Assert.Equal(a, waiting.Current.Active);
        Assert.Equal(b, Assert.Single(waiting.Candidates));
        Assert.Null(waiting.Rollback);
        await Run("publish", a, b.Generation);
        var live = await service.CatalogAsync(_config, _table, default);
        Assert.Empty(live.Candidates);
        Assert.Equal(a, live.Rollback!.Generation);
        Assert.Equal(b.Generation, live.Current.Active);
    }

    [Fact]
    public async Task ConfigurationChangeDuringVerificationRejectsSwitch()
    {
        var initial = await Run("rebuild");
        var checks = 0;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RunCheckedAsync(_config, _table, "publish", initial.Receipt!.Generation,
                "none", false, default, false, () => ++checks == 1));
        Assert.Equal("config_version_conflict", failure.Message);
        Assert.Null(_target.Active);
        Assert.Equal(0, _target.Publications);
    }

    [Fact]
    public void SqlScopeRejectsBusinessTables()
    {
        Assert.Throws<InvalidOperationException>(() => ReplicaSqlWriter.Read("ods", _table));
        Assert.Throws<NameGuardException>(() => ReplicaSqlWriter.Read("ods", _table with { TargetTable = "lw5_bad.name" }));
    }

    [Fact]
    public void SingleReplicaIsNeverImplicit()
    {
        var table = _table with { TargetTable = "lw5_qa", PartitionColumn = null };
        var schema = new TableSchema(null, table.SourceTable,
            [new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 15, 0, IsPrimaryKey: true)], "w5");
        var ddl = ReplicaSqlWriter.Create("ods", table, schema).Sql;
        Assert.DoesNotContain("replication_num", ddl);
        Assert.DoesNotContain("IF NOT EXISTS", ddl);
        Assert.Contains("\"replication_num\"=\"1\"", ReplicaSqlWriter.Create("ods", table, schema, true).Sql);
    }

    [Theory]
    [InlineData("2.1.5", false, false)]
    [InlineData("4.0.8-rc02-bc8ea1bac6d", true, false)]
    [InlineData("4.1.3", true, true)]
    public void CompressionPolicyDoesNotExtrapolateToLegacyDoris(string version, bool gzip, bool zstd)
    {
        var capabilities = DorisCompressionVersionSupport.Resolve(version);
        Assert.Equal(gzip, capabilities.Gzip);
        Assert.Equal(zstd, capabilities.Zstd);
        Assert.Equal(gzip || zstd, capabilities.Verified);
    }

    [Fact]
    public async Task LostPublicationReceiptIsResolvedByReadingTheViewAfterRestart()
    {
        var build = await Run("rebuild");
        _target.Fault = "lost";
        await Assert.ThrowsAsync<IOException>(() => Run("publish", id: build.Receipt!.Generation));
        var restarted = new ReplicaService(_reader, _target);
        var status = await restarted.RunAsync(_config, _table, "status", null, null, false, default);
        Assert.Equal(build.Receipt!.Generation, status.Active);
        await restarted.RunAsync(_config, _table, "publish", status.Active, status.Active, false, default);
        Assert.Equal(1, _target.Publications);
    }

    [Fact]
    public async Task ConcurrentOwnerCannotBuildAgainstStaleGeneration()
    {
        var build = await Run("rebuild");
        var active = build.Receipt!.Generation;
        await Run("publish", id: active);
        var names = _target.Data.Keys.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("refresh", "none"));
        Assert.Equal(names, _target.Data.Keys.ToArray());
        var path = Path.Combine(_config.StateDbPath + ".replicas", build.View + ".lock");
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAsync<IOException>(() => Run("rebuild", active));
        Assert.Equal(names, _target.Data.Keys.ToArray());
    }

    private sealed class Reader : FakeSourceAdapter
    {
        public long[] Keys = [1, 2];
        public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            Assert.IsType<FullScanSplit>(split);
            await Task.Yield();
            foreach (var key in Keys) yield return new RowRecord([key]);
        }
    }

    private sealed class Target : IReplicaTarget
    {
        public readonly Dictionary<string, HashSet<long>> Data = [];
        public string? Active;
        public int Publications;
        public string? Fault;
        public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) => Task.CompletedTask;
        public Task CreateReplicaAsync(DorisSinkConfig sink, TableSyncConfig table, TableSchema schema,
            string? previous, bool singleReplica, CancellationToken ct)
        {
            Data.Add(table.TargetTable, previous == null ? [] : new HashSet<long>(Data[previous]));
            return Task.CompletedTask;
        }
        public Task<string?> ReplicaViewAsync(DorisSinkConfig sink, string view, CancellationToken ct) =>
            Task.FromResult(Active);
        public Task PublishReplicaAsync(DorisSinkConfig sink, string view, TableSyncConfig table, bool initial, CancellationToken ct)
        {
            Active = table.TargetTable;
            Publications++;
            if (Fault == "lost") throw new IOException("simulated response loss");
            return Task.CompletedTask;
        }
        public async IAsyncEnumerable<RowRecord> ReadReplicaAsync(DorisSinkConfig sink, TableSyncConfig table,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var key in Data[table.TargetTable.EndsWith("_current") ? Active! : table.TargetTable])
                yield return new RowRecord([key]);
        }
        public Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporary, CancellationToken ct)
        {
            var row = payload.ToArray();
            var key = (long)(row[0] - '0');
            if (row[^2] == '1') Data[table.TargetTable].Remove(key);
            else if (Fault != "missing") Data[table.TargetTable].Add(key);
            return Task.FromResult(new StreamLoadResult(label, "Success", 1, 0, row.Length, null,
                Fault == "unknown" ? LoadState.Pending : LoadState.Visible));
        }
    }
}
