using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// Exercise the real engine, target locks, and SQLite recovery journal. The two
/// in-memory adapters retain their external state across engine reconstruction.
/// </summary>
public sealed class PartitionRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-repair-");
    private readonly DateOnly _day = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
    private readonly LetheWakeConfig _config;
    private readonly TableSyncConfig _table;
    private readonly PipelineIdentity _identity;
    private readonly Source _source;
    private readonly Sink _sink;
    private readonly PartitionFingerprint _expected;
    private readonly PartitionFingerprint _original;

    public PartitionRecoveryTests()
    {
        _config = CreateConfig(Path.Combine(_directory.FullName, "state.db"));
        _table = _config.Tables.Single() with { ChecksumNumericColumn = "QTY", ChecksumColumns = ["ORDER_ID"] };
        _config = _config with { Tables = [_table] };
        _identity = TablePlan.Create(_config, _table).Identity;
        _expected = new PartitionFingerprint(_day, 1, 10m, 17);
        _original = new PartitionFingerprint(_day, 3, 30m, 41);
        _source = new Source { Current = _expected };
        _sink = new Sink { Staged = _expected, Formal = _original };
    }

    private SqliteStateStore Store => new(_config.StateDbPath);
    private SyncEngineService Restart() => new([_source], _sink, Store);

    private Task<InspectionReport> InspectAsync() =>
        Restart().RunInspectionAsync(_config, _table, true, CancellationToken.None);

    private Task<SyncRunReport> RebuildAsync() =>
        Restart().RebuildPartitionAsync(_config, _table, _day, CancellationToken.None);

    private async Task AssertClosedAsync()
    {
        Assert.Empty(await Store.GetPendingAsync(_identity, CancellationToken.None));
        Assert.Empty(await Store.GetOpenBatchesAsync(_identity, CancellationToken.None));
        Assert.Null(await Store.GetCheckpointAsync(_identity, CancellationToken.None));
        Assert.Equal(0, _source.AckCount);
    }

    private async Task AssertFailureAsync(InspectionReport result, string failure)
    {
        Assert.False(result.Succeeded);
        Assert.Contains(failure, result.ErrorMessage);
        Assert.Empty(result.HealedPartitions);
        Assert.Empty(result.VerifiedPartitions ?? []);
        Assert.Empty(_sink.RefreshedMvs);

        var diff = Assert.Single(result.Mismatches);
        Assert.Equal(_day, diff.PartitionDay);
        Assert.Equal(_original.RowCount, diff.TargetRowCount);
        Assert.Equal(_original.HashChecksum, diff.TargetHashChecksum);
        var saved = Assert.Single(await Store.GetRecentInspectionReportsAsync(_table.Name, 1, CancellationToken.None));
        Assert.False(saved.Succeeded);
        Assert.Contains(failure, saved.ErrorMessage);
        Assert.Equal(diff, Assert.Single(saved.Mismatches));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("sum")]
    [InlineData("hash")]
    [InlineData("wrong-day")]
    [InlineData("empty")]
    public async Task TemporaryMismatch_DoesNotSwapAndPreservesOriginalDifference(string fault)
    {
        _sink.Staged = fault switch
        {
            "count" => _expected with { RowCount = 2 },
            "sum" => _expected with { NumericChecksum = 9.99999m },
            "hash" => _expected with { HashChecksum = 18 },
            "wrong-day" => _expected with { PartitionDay = _day.AddDays(1) },
            _ => null
        };

        var report = await InspectAsync();

        await AssertFailureAsync(report, fault == "wrong-day" ? "partition_range_invalid" : "temporary_partition_mismatch");
        Assert.Empty(_sink.ReplacedPartitions);
        Assert.Equal(_original, _sink.Formal);
        Assert.Equal(Assert.Single(_sink.StreamLoads).TemporaryPartition, Assert.Single(_sink.Dropped));
        await AssertClosedAsync();
    }

    [Fact]
    public async Task ConcurrentModification_RechecksSourceAfterStagingBeforeSwap()
    {
        _source.AfterRead = () => _source.Current = _expected with { HashChecksum = 91 };

        var report = await InspectAsync();

        await AssertFailureAsync(report, "source_partition_changed");
        Assert.Equal(_expected.HashChecksum, report.Mismatches.Single().SourceHashChecksum);
        Assert.Empty(_sink.ReplacedPartitions);
        Assert.Equal(_original, _sink.Formal);
        Assert.Single(_sink.Dropped);
        await AssertClosedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyRead_IsNotProofOfAnEmptySource(bool interrupted)
    {
        _source.SkipRead = true;
        if (interrupted) _source.AfterRead = () => throw new IOException("source_interrupted");
        _sink.Staged = null;

        var report = await InspectAsync();

        await AssertFailureAsync(report, interrupted ? "source_interrupted" : "partition_row_count_mismatch");
        Assert.Empty(_sink.StreamLoads);
        Assert.Empty(_sink.ReplacedPartitions);
        Assert.Equal(_original, _sink.Formal);
        Assert.Single(_sink.Dropped);
        await AssertClosedAsync();
    }

    [Fact]
    public async Task VerifiedEmptySource_RemovesOnlyConfirmedGhostRows()
    {
        _source.Current = null;
        _sink.Staged = null;

        var report = await InspectAsync();

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal("ExtraInTarget", Assert.Single(report.Mismatches).Reason);
        Assert.Equal(_day, Assert.Single(report.HealedPartitions));
        Assert.Equal(_day, Assert.Single(report.VerifiedPartitions!));
        Assert.Empty(_sink.StreamLoads);
        Assert.Null(_sink.Formal);
        Assert.Single(_sink.ReplacedPartitions);
        Assert.Single(_sink.RefreshedMvs);
        Assert.True(_source.SourceChecks >= 3);
        Assert.Empty((await InspectAsync()).Mismatches);
        Assert.Single(_sink.ReplacedPartitions);
        await AssertClosedAsync();
    }

    [Fact]
    public async Task LostSwapReply_AfterRemoteCommit_ReconcilesWithoutSecondSwapOrUpload()
    {
        _sink.LoseReply = true;
        var report = await InspectAsync();
        await AssertFailureAsync(report, "lost_swap_reply");
        var op = Assert.Single(await Store.GetPendingAsync(_identity, CancellationToken.None));
        Assert.Equal(OperationKind.Repair, op.Kind);
        Assert.Equal(OperationState.Replacing, op.State);
        Assert.Equal(_expected, op.Expected);
        Assert.Equal(Assert.Single(_sink.ReplacedPartitions).TempPartition, op.Name);
        Assert.Empty(_sink.Dropped);

        var recovered = await RebuildAsync();

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(op.Name, Assert.Single(_sink.ExistenceChecks));
        Assert.Single(_sink.StreamLoads);
        Assert.Single(_sink.ReplacedPartitions);
        Assert.Single(_sink.RefreshedMvs);
        Assert.Equal(_expected, _sink.Formal);
        await AssertClosedAsync();
    }

    [Fact]
    public async Task UnknownTemporaryState_DoesNotGuessWhetherReplacementHappened()
    {
        _sink.LoseReply = true;
        Assert.False((await RebuildAsync()).Succeeded);
        _sink.UnknownExistence = true;

        var blocked = await RebuildAsync();

        Assert.False(blocked.Succeeded);
        Assert.Contains("partition_outcome_unknown", blocked.ErrorMessage);
        Assert.Single(_sink.ReplacedPartitions);
        Assert.Empty(_sink.RefreshedMvs);
        Assert.Single(await Store.GetPendingAsync(_identity, CancellationToken.None));

        _sink.UnknownExistence = false;
        Assert.True((await RebuildAsync()).Succeeded);
        Assert.Single(_sink.ReplacedPartitions);
        await AssertClosedAsync();
    }

    [Theory]
    [InlineData(true, "temporary_partition_mismatch")]
    [InlineData(false, "source_partition_changed")]
    public async Task InterruptedBeforeSwap_RevalidatesTheSurvivingTemporaryPartitionAndSource(
        bool stagedChanged, string expectedFailure)
    {
        _sink.InterruptBeforeSwap = true;
        var failed = await RebuildAsync();
        Assert.False(failed.Succeeded);
        Assert.Contains("swap_not_sent", failed.ErrorMessage);
        var name = Assert.Single(_sink.StreamLoads).TemporaryPartition;

        _sink.InterruptBeforeSwap = false;
        if (stagedChanged) _sink.Staged = _expected with { HashChecksum = 0 };
        else _source.Current = _expected with { HashChecksum = 0 };
        var blocked = await RebuildAsync();
        Assert.False(blocked.Succeeded);
        Assert.Contains(expectedFailure, blocked.ErrorMessage);
        Assert.Equal(_original, _sink.Formal);
        Assert.Empty(_sink.ReplacedPartitions);
        Assert.Empty(_sink.RefreshedMvs);
        Assert.Equal(name, Assert.Single(await Store.GetPendingAsync(_identity, CancellationToken.None)).Name);

        _sink.Staged = _source.Current = _expected;
        var resumed = await RebuildAsync();
        Assert.True(resumed.Succeeded, resumed.ErrorMessage);
        Assert.Equal(name, Assert.Single(_sink.ReplacedPartitions).TempPartition);
        Assert.Single(_sink.StreamLoads);
        Assert.Single(_sink.RefreshedMvs);
        await AssertClosedAsync();
    }

    [Fact]
    public async Task FailedPostcheck_KeepsEvidenceAndRequiresFormalDataToMatchBeforeCompletion()
    {
        _sink.CorruptAfterSwap = true;
        var report = await InspectAsync();
        await AssertFailureAsync(report, "partition_recheck_failed");

        var blocked = await RebuildAsync();

        Assert.False(blocked.Succeeded);
        Assert.Contains("partition_recheck_failed", blocked.ErrorMessage);
        Assert.Single(_sink.ReplacedPartitions);
        Assert.Empty(_sink.Dropped);
        Assert.Empty(_sink.RefreshedMvs);
        var pending = Assert.Single(await Store.GetPendingAsync(_identity, CancellationToken.None));
        Assert.Equal(_expected, pending.Expected);

        _sink.Formal = _expected;
        var recovered = await RebuildAsync();
        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Single(_sink.ReplacedPartitions);
        Assert.Single(_sink.StreamLoads);
        Assert.Single(_sink.RefreshedMvs);
        await AssertClosedAsync();
    }

    [Fact]
    public async Task CleanupFailure_PersistsBothErrorsAndReleasesOldBatchOnRetry()
    {
        _sink.Staged = _expected with { HashChecksum = 0 };
        _sink.FailDrop = true;

        var report = await InspectAsync();

        await AssertFailureAsync(report, "temporary_partition_mismatch");
        Assert.Contains("drop_interrupted", report.ErrorMessage);
        var op = Assert.Single(await Store.GetPendingAsync(_identity, CancellationToken.None));
        Assert.Equal(OperationKind.Cleanup, op.Kind);
        Assert.Equal(Assert.Single(_sink.StreamLoads).TemporaryPartition, op.Name);
        Assert.Equal(op.Name, Assert.Single(_sink.Dropped));
        Assert.Empty(_sink.ReplacedPartitions);

        _sink.FailDrop = false;
        _sink.Staged = _expected;
        var retried = await RebuildAsync();
        Assert.True(retried.Succeeded, retried.ErrorMessage);
        Assert.Equal(new[] { op.Name, op.Name }, _sink.Dropped);
        Assert.NotEqual(op.Name, Assert.Single(_sink.ReplacedPartitions).TempPartition);
        Assert.Single(_sink.RefreshedMvs);
        await AssertClosedAsync();
    }

    private sealed class Source : FakeSourceAdapter
    {
        public PartitionFingerprint? Current { get; set; }
        public int SourceChecks { get; private set; }
        public bool SkipRead { get; set; }
        public Action? AfterRead { get; set; }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct)
        {
            SourceChecks++;
            return Task.FromResult<IReadOnlyList<PartitionFingerprint>>(Current is null ? [] : [Current]);
        }

        public override async IAsyncEnumerable<RowRecord> ReadPartitionAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly partitionDay,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (!SkipRead && Current is not null)
            {
                yield return new RowRecord([1L, 10m, partitionDay.ToDateTime(TimeOnly.MinValue), null]);
            }
            AfterRead?.Invoke();
        }
    }

    private sealed class Sink : FakeDorisSink, INamedPartitionSink
    {
        private readonly HashSet<string> _temporary = [];
        public PartitionFingerprint? Staged { get; set; }
        public PartitionFingerprint? Formal { get; set; }
        public bool LoseReply { get; set; }
        public bool InterruptBeforeSwap { get; set; }
        public bool UnknownExistence { get; set; }
        public bool CorruptAfterSwap { get; set; }
        public bool FailDrop { get; set; }
        public List<string> Dropped { get; } = [];
        public List<string> ExistenceChecks { get; } = [];

        public Task CreateNamedPartitionAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct)
        {
            Assert.True(_temporary.Add(name));
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct)
        {
            Assert.Contains(name, _temporary);
            return Task.FromResult<IReadOnlyList<PartitionFingerprint>>(Staged is null ? [] : [Staged]);
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>(Formal is null ? [] : [Formal]);

        public override Task<bool?> TemporaryPartitionExistsAsync(
            DorisSinkConfig sink, TableSyncConfig table, string name, CancellationToken ct)
        {
            ExistenceChecks.Add(name);
            return Task.FromResult<bool?>(UnknownExistence ? null : _temporary.Contains(name));
        }

        public override async Task ReplacePartitionWithTemporaryAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly partitionDay, string temporaryPartitionName, CancellationToken ct)
        {
            if (InterruptBeforeSwap) throw new IOException("swap_not_sent");
            await base.ReplacePartitionWithTemporaryAsync(sink, table, partitionDay, temporaryPartitionName, ct);
            Assert.True(_temporary.Remove(temporaryPartitionName));
            Formal = CorruptAfterSwap ? Staged! with { HashChecksum = 0 } : Staged;
            if (LoseReply) throw new IOException("lost_swap_reply");
        }

        public override Task DropTemporaryPartitionIfExistsAsync(
            DorisSinkConfig sink, TableSyncConfig table, string temporaryPartitionName, CancellationToken ct)
        {
            Dropped.Add(temporaryPartitionName);
            if (FailDrop) throw new IOException("drop_interrupted");
            _temporary.Remove(temporaryPartitionName);
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _config.StateDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString());
        SqliteConnection.ClearPool(connection);
        _directory.Delete(recursive: true);
    }
}
