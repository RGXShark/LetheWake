using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class BatchSafetyTests
{
    [Theory]
    [InlineData("running")]
    [InlineData("filtered")]
    [InlineData("short")]
    [InlineData("foreign")]
    [InlineData("unknown")]
    [InlineData("failed")]
    [InlineData("committed")]
    public async Task SecondUnconfirmedBatchMustBlockEntireRun(string scenario)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lw_{Guid.NewGuid():N}", "state.db");
        var store = new SqliteStateStore(path);
        var config = CreateConfig(path);
        var table = config.Tables[0] with { BatchRowCount = 1, WriteParallelism = 1 };
        var source = new FakeSourceAdapter();
        var sink = new FaultSink();
        var engine = new SyncEngineService([source], sink, store);
        var full = await engine.RunTableSyncAsync(config, table, SyncMode.Full, default);
        Assert.True(full.Succeeded, full.ErrorMessage);
        var before = await store.GetWatermarkAsync(config.ProjectName, table.Name, default);
        sink.Fault = scenario;
        sink.RefreshedMvs.Clear();

        var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
        Assert.False(report.Succeeded);
        Assert.Equal(2, report.RowsRead);
        Assert.Equal(1, report.RowsLoaded);
        Assert.Equal(2, report.BatchesSent);
        Assert.Equal(before, await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
        Assert.Equal(0, source.AckCount);
        Assert.Empty(sink.RefreshedMvs);
    }

    [Fact]
    public async Task PendingLoadNeverReplacesPartition()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lw_{Guid.NewGuid():N}", "state.db");
        var config = CreateConfig(path);
        var sink = new FaultSink { Fault = "running", FailAt = 1 };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(path));
        var report = await engine.RebuildPartitionAsync(config, config.Tables[0], DateOnly.FromDateTime(DateTime.Today), default);
        Assert.False(report.Succeeded);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
    }

    private sealed class FaultSink : FakeDorisSink
    {
        private int _index;
        public string? Fault { get; set; }
        public int FailAt { get; init; } = 2;

        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporary, CancellationToken ct)
        {
            if (Fault is null || Interlocked.Increment(ref _index) != FailAt)
            {
                return base.WriteStreamLoadAsync(sink, table, payload, label, compression, temporary, ct);
            }

            return Task.FromResult(Fault switch
            {
                "filtered" => new StreamLoadResult(label, "Success", 1, 1, payload.Length, null),
                "short" => new StreamLoadResult(label, "Success", 0, 0, payload.Length, null),
                "foreign" => new StreamLoadResult("unrelated", "Success", 1, 0, payload.Length, null),
                "unknown" => new StreamLoadResult(label, "VISIBLE", null, null, payload.Length, null, LoadState.Visible),
                "failed" => new StreamLoadResult(label, "Fail", 0, 0, payload.Length, null),
                "committed" => new StreamLoadResult(label, "Publish Timeout", 1, 0, payload.Length, null),
                _ => new StreamLoadResult(label, "Label Already Exists", 0, 0, payload.Length, null, ExistingJobStatus: "RUNNING")
            });
        }
    }
}
