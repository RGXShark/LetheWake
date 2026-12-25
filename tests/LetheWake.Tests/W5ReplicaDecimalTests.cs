using System.Runtime.CompilerServices;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class W5ReplicaDecimalTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("lw-decimal-");
    private readonly OracleRows _source = new();
    private readonly DorisRows _target = new();
    private readonly LetheWakeConfig _config;

    public W5ReplicaDecimalTests()
    {
        var config = CreateConfig(Path.Combine(_dir.FullName, "state.db"));
        _config = config with
        {
            Tables = [config.Tables.Single() with
            {
                SourceTable = "UNIT_EXT", Columns = ["ORDER_ID", "LEAK_RATE", "TAG"],
                MappingOverrides = [new MappingOverride
                {
                    SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)",
                    Confirmed = true, Reason = "Synthetic Oracle NUMBER(*,20)"
                }]
            }]
        };
    }

    public void Dispose() => _dir.Delete(true);

    private Task<ReplicaResult> Run(string action, string expected = "none", string? generation = null) =>
        new ReplicaService(_source, _target).RunAsync(_config, _config.Tables.Single(), action,
            generation, expected, false, default);

    [Theory]
    [InlineData(".12345678901234567891", "0.12345678901234567891")]
    [InlineData(".00000000000000000001", "0.00000000000000000001")]
    [InlineData(".5", "0.50000000000000000000")]
    [InlineData("1", "1.00000000000000000000")]
    [InlineData("1.12345678901234567891", "1.12345678901234567891")]
    [InlineData("-0", "0.00000000000000000000")]
    [InlineData("-5.10E-2", "-0.05100000000000000000")]
    [InlineData("99999999999999999999999999999999999999E-20", "999999999999999999.99999999999999999999")]
    [InlineData(null, null)]
    public async Task RebuildPublishAndRefreshAgreeOnExactValue(string? oracle, string? doris)
    {
        _source.Rate = oracle;
        _target.Rate = doris;
        var first = (await Run("rebuild")).Receipt!;
        Assert.Equal("1\u0001" + (doris ?? "\\N") + "\u0001001\u00010\u0002", _target.Writes.Single());
        await Run("publish", generation: first.Generation);
        var repeat = (await Run("refresh", first.Generation)).Receipt!;
        Assert.Equal(first.Digest, repeat.Digest);
        Assert.Equal(0, repeat.Batches);
        Assert.Single(_target.Writes);
    }

    [Theory]
    [InlineData(".12345678901234567891", "0.12345678901234567892", "001")]
    [InlineData(null, "0.00000000000000000000", "001")]
    [InlineData(null, null, "1")]
    public async Task ChangedDigitNullOrTextStillBlocksPublication(string? oracle, string? doris, string tag)
    {
        _source.Rate = oracle;
        _target.Rate = doris;
        _target.Tag = tag;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("rebuild"));
        Assert.Equal("snapshot_check_failed", ex.Message);
        Assert.Null(_target.Active);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("1E-21")]
    [InlineData("1E18")]
    public async Task UnrepresentableValueFailsBeforeUpload(string value)
    {
        _source.Rate = value;
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("rebuild"));
        Assert.Empty(_target.Writes);
    }

    [Theory]
    [InlineData("0001")]
    [InlineData("1E0")]
    [InlineData("1.000")]
    [InlineData(" 1 ")]
    public async Task TargetTextMustStayLiteral(string changed)
    {
        var table = _config.Tables.Single() with
        {
            MappingOverrides = [new MappingOverride { SourceColumn = "LEAK_RATE", TargetType = "VARCHAR(128)",
                Confirmed = true, Reason = "Canonical text" }]
        };
        var cfg = _config with { Tables = [table] };
        _source.Rate = "1.000";
        _target.Rate = "1";
        var service = new ReplicaService(_source, _target);
        var built = await service.RunAsync(cfg, table, "rebuild", null, "none", false, default);
        _target.Rate = changed;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunAsync(cfg, table,
            "publish", built.Receipt!.Generation, "none", false, default));
        Assert.Equal("snapshot_check_failed", ex.Message);
        Assert.Null(_target.Active);
    }

    private sealed class OracleRows : FakeSourceAdapter, ISourceAdapter
    {
        public string? Rate;

        Task<TableSchema> ISourceAdapter.DescribeTableAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult(new TableSchema("WAFER", "UNIT_EXT",
            [
                new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 15, 0, IsPrimaryKey: true),
                new("LEAK_RATE", CanonicalType.Decimal, "NUMBER", true, null, 20),
                new("TAG", CanonicalType.String, "VARCHAR2", true, MaxLength: 32)
            ], "unit-ext"));

        public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new RowRecord([1L, Rate, "001"]);
        }
    }

    [Fact]
    public async Task LostPublicationResponseIsReconciledWithoutRepeatingDdl()
    {
        var generation = (await Run("rebuild")).Receipt!.Generation;
        _target.LoseResponse = true;
        await Assert.ThrowsAsync<IOException>(() => Run("publish", "none", generation));
        Assert.True((await Run("status")).PublicationUnconfirmed);
        _target.Tag = "bad";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("publish", generation, generation));
        Assert.True((await Run("status")).PublicationUnconfirmed);
        _target.Tag = "001";
        await Run("publish", generation, generation);
        Assert.False((await Run("status")).PublicationUnconfirmed);
        Assert.Equal(1, _target.DdlCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartAfterBatchConfirmationChecksPrefixBeforeSkipping(bool mutate)
    {
        _target.FailReadOnce = true;
        await Assert.ThrowsAsync<TimeoutException>(() => Run("rebuild"));
        Assert.Single(_target.Writes);
        if (mutate)
        {
            _source.Rate = "0.5";
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("rebuild"));
            Assert.Equal("recovery_content_changed", ex.Message);
        }
        else
        {
            var completed = await Run("rebuild");
            Assert.Equal(1, completed.Receipt!.Rows);
        }
        Assert.Single(_target.Writes);
        Assert.Empty(_dir.GetFiles("*.build", SearchOption.AllDirectories));
    }

    private sealed class DorisRows : IReplicaTarget
    {
        public bool FailReadOnce;
        public int DdlCalls;
        public bool LoseResponse;
        public string? Active;
        public string? Rate;
        public string Tag = "001";
        public List<string> Writes { get; } = [];

        public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) => Task.CompletedTask;
        public Task CreateReplicaAsync(DorisSinkConfig sink, TableSyncConfig table, TableSchema schema,
            string? previous, bool singleReplica, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReplicaViewAsync(DorisSinkConfig sink, string view, CancellationToken ct) =>
            Task.FromResult(Active);
        public Task PublishReplicaAsync(DorisSinkConfig sink, string view, TableSyncConfig table,
            bool initial, CancellationToken ct)
        {
            DdlCalls++;
            Active = table.TargetTable;
            if (LoseResponse) throw new IOException("response_lost");
            return Task.CompletedTask;
        }
        public async IAsyncEnumerable<RowRecord> ReadReplicaAsync(DorisSinkConfig sink, TableSyncConfig table,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (FailReadOnce)
            {
                FailReadOnce = false;
                throw new TimeoutException();
            }
            yield return new RowRecord([1L, Rate, Tag]);
        }
        public Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporary, CancellationToken ct)
        {
            Writes.Add(Encoding.UTF8.GetString(payload.Span));
            return Task.FromResult(new StreamLoadResult(label, "Success", 1, 0, payload.Length, null, LoadState.Visible));
        }
    }
}
