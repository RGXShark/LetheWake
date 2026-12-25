using System.IO.Compression;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

public sealed class SyncEngineServiceTests
{
    [Fact]
    public async Task RunTableSyncAsync_FullAndIncremental_StreamsBatchesUpdatesWatermarkAndRefreshesMv()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_test_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = CreateConfig(dbPath);
            var table = config.Tables[0];

            var fullReport = await engine.RunTableSyncAsync(config, table, SyncMode.Full, CancellationToken.None);

            Assert.True(fullReport.Succeeded);
            Assert.Equal(5, fullReport.RowsRead);
            Assert.Equal(5, fullReport.RowsLoaded);
            Assert.Equal(3, fullReport.BatchesSent); // batch size = 2 => 2 + 2 + 1
            Assert.Single(sink.RefreshedMvs);
            Assert.Equal("dws_mes_order_wide", sink.RefreshedMvs[0]);

            var savedWatermark = await store.GetWatermarkAsync(config.ProjectName, table.Name, CancellationToken.None);
            Assert.NotNull(savedWatermark);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), savedWatermark!.LastUpdateTime);

            var incReport = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, CancellationToken.None);

            Assert.True(incReport.Succeeded);
            Assert.Equal(2, incReport.RowsRead);
            Assert.Equal(1, source.AckCount);
            var afterIncWm = await store.GetWatermarkAsync(config.ProjectName, table.Name, CancellationToken.None);
            Assert.Equal(99L, afterIncWm!.LastSequence);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task RunInspectionAsync_AutoHealsMismatchedPartitionWithAtomicSwap()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_inspect_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = CreateConfig(dbPath);
            var table = config.Tables[0];

            var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, CancellationToken.None);

            Assert.True(report.Succeeded);
            Assert.Single(report.Mismatches);
            Assert.Single(report.HealedPartitions);
            Assert.Single(sink.ReplacedPartitions);
            Assert.Contains(sink.StreamLoads, x => x.TemporaryPartition is not null);
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task RunTableSyncAsync_AutoDiscoversColumnsWhenConfigColumnsEmpty()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_autodisc_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = CreateConfig(dbPath);
            var tableWithoutCols = config.Tables[0] with { Columns = [], PrimaryKeys = [] };

            var report = await engine.RunTableSyncAsync(config with { Tables = [tableWithoutCols] }, tableWithoutCols, SyncMode.Full, CancellationToken.None);

            Assert.True(report.Succeeded);
            Assert.Equal(1, source.DescribeCount);
            Assert.Equal(5, report.RowsRead);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task RunTableSyncAsync_RejectsConcurrentRunWithTargetBusy()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_lock_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = CreateConfig(dbPath);
            var table = config.Tables[0];

            await using var heldLock = await store.TryAcquireTableLockAsync(config.ProjectName, table.Name, CancellationToken.None);
            Assert.NotNull(heldLock);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, CancellationToken.None);

            Assert.False(report.Succeeded);
            Assert.Contains("target_busy", report.ErrorMessage);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task RunTableSyncAsync_AbortsOnSchemaFingerprintDrift()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_drift_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = CreateConfig(dbPath);
            var pinnedTable = config.Tables[0] with { ExpectedSchemaFingerprint = "different-fingerprint" };
            config = config with { Tables = [pinnedTable] };

            var report = await engine.RunTableSyncAsync(config, pinnedTable, SyncMode.Full, CancellationToken.None);

            Assert.False(report.Succeeded);
            Assert.Contains("source_schema_changed", report.ErrorMessage);
            Assert.Empty(sink.StreamLoads);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task PreviewTableAsync_ReturnsBoundedEncodedRows()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lethewake_preview_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteStateStore(dbPath);
            var source = new FakeSourceAdapter();
            var sink = new FakeDorisSink();
            var engine = new SyncEngineService([source], sink, store);
            var config = CreateConfig(dbPath);

            var preview = await engine.PreviewTableAsync(config, config.Tables[0], limit: 2, CancellationToken.None);

            Assert.Equal("mes_work_order", preview.TableName);
            Assert.Equal(2, preview.Rows.Count);
            Assert.Contains("\u0001", preview.Rows[0].EncodedPayload);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    internal static LetheWakeConfig CreateConfig(string stateDbPath)
    {
        return new LetheWakeConfig
        {
            ProjectName = "test-proj",
            StateDbPath = stateDbPath,
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_oracle"] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
            },
            Doris = new DorisSinkConfig
            {
                Database = "ods_mfg",
                Compression = CompressionKind.Zstd
            },
            Inspection = new InspectionConfig
            {
                HotWindowDays = 3,
                AutoHealOnMismatch = true,
                RefreshMvAfterHeal = true
            },
            Tables =
            [
                new TableSyncConfig
                {
                    Name = "mes_work_order",
                    SourceName = "mes_oracle",
                    SourceTable = "WORK_ORDER",
                    TargetTable = "ods_mes_work_order",
                    Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
                    PrimaryKeys = ["ORDER_ID"],
                    PartitionColumn = "CREATE_TIME",
                    UpdateTimeColumn = "UPDATE_TIME",
                    Parallelism = 2,
                    BatchRowCount = 2,
                    DownstreamMaterializedViews = ["dws_mes_order_wide"]
                }
            ]
        };
    }

    internal class FakeSourceAdapter : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;
        public int AckCount { get; private set; }
        public int DescribeCount { get; private set; }

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            CancellationToken ct)
        {
            DescribeCount++;
            ColumnSchema[] cols =
            [
                new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
                new("QTY", CanonicalType.Decimal, "NUMBER", true, 18, 4),
                new("CREATE_TIME", CanonicalType.DateTime, "DATE", false),
                new("UPDATE_TIME", CanonicalType.DateTime, "DATE", true)
            ];
            return Task.FromResult(new TableSchema(table.SourceSchema, table.SourceTable, cols, "fake-fp"));
        }

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            CancellationToken ct)
        {
            IReadOnlyList<SplitSpec> splits =
            [
                new FullScanSplit("s0"),
                new FullScanSplit("s1")
            ];
            return Task.FromResult(splits);
        }

        public virtual async IAsyncEnumerable<RowRecord> ReadSplitAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            SplitSpec split,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var wm = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
            if (split.SplitId == "s0")
            {
                yield return new RowRecord([1L, 10m, wm.Date, wm.DateTime], RowOperation.Upsert, wm);
                yield return new RowRecord([2L, 20m, wm.Date, wm.DateTime], RowOperation.Upsert, wm);
                yield return new RowRecord([3L, 30m, wm.Date, wm.DateTime], RowOperation.Upsert, wm);
            }
            else
            {
                yield return new RowRecord([4L, 40m, wm.Date, wm.DateTime], RowOperation.Upsert, wm);
                yield return new RowRecord([5L, 50m, wm.Date, wm.DateTime], RowOperation.Upsert, wm);
            }
        }

        public virtual async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            SyncWatermark? watermark,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var wm = new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero);
            yield return new RowRecord([2L, 25m, wm.Date, wm.DateTime], RowOperation.Upsert, wm, 98L);
            yield return new RowRecord([3L, null, wm.Date, wm.DateTime], RowOperation.Delete, wm, 99L);
        }

        public virtual async IAsyncEnumerable<RowRecord> ReadPartitionAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            DateOnly partitionDay,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            for (var i = 0; i < 100; i++)
            {
                yield return new RowRecord([i, 10m, partitionDay.ToDateTime(TimeOnly.MinValue), null]);
            }
        }

        public virtual Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            DateOnly fromDay,
            DateOnly toDay,
            CancellationToken ct)
        {
            IReadOnlyList<PartitionFingerprint> fps =
            [
                new PartitionFingerprint(toDay, 100, 1000m)
            ];
            return Task.FromResult(fps);
        }

        public virtual Task AcknowledgeWatermarkAsync(
            SourceConnectionConfig connection,
            TableSyncConfig table,
            SyncWatermark watermark,
            CancellationToken ct)
        {
            AckCount++;
            return Task.CompletedTask;
        }
    }

    internal class FakeDorisSink : IDorisSink
    {
        public List<(string Label, string? TemporaryPartition)> StreamLoads { get; } = [];
        public List<(DateOnly Day, string TempPartition)> ReplacedPartitions { get; } = [];
        public List<string> RefreshedMvs { get; } = [];

        public Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct) => Task.CompletedTask;

        public virtual Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            ReadOnlyMemory<byte> payload,
            string label,
            CompressionKind compression,
            string? temporaryPartitionName,
            CancellationToken ct)
        {
            lock (StreamLoads)
            {
                StreamLoads.Add((label, temporaryPartitionName));
            }

            var rawBytes = DecompressForCount(payload.ToArray(), compression);
            long rows = 0;
            foreach (var b in rawBytes)
            {
                if (b == DorisRowEncoder.LineDelimiter)
                {
                    rows++;
                }
            }

            return Task.FromResult(new StreamLoadResult(label, "Success", rows, 0, payload.Length, "OK"));
        }

        private static byte[] DecompressForCount(byte[] data, CompressionKind compression)
        {
            if (compression == CompressionKind.None)
            {
                return data;
            }

            using var input = new MemoryStream(data);
            using var output = new MemoryStream();
            using Stream stream = compression == CompressionKind.Zstd
                ? new ZstandardStream(input, CompressionMode.Decompress)
                : new GZipStream(input, CompressionMode.Decompress);
            stream.CopyTo(output);
            return output.ToArray();
        }

        public virtual Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            DateOnly fromDay,
            DateOnly toDay,
            CancellationToken ct)
        {
            IReadOnlyList<PartitionFingerprint> fps;
            lock (ReplacedPartitions)
            {
                fps =
                [
                    ReplacedPartitions.Any(x => x.Day == toDay) ? new PartitionFingerprint(toDay, 100, 1000m) : new PartitionFingerprint(toDay, 99, 990m)
                ];
            }
            return Task.FromResult(fps);
        }

        public virtual Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>([new(day, 100, 1000m)]);

        public virtual Task<bool?> TemporaryPartitionExistsAsync(DorisSinkConfig sink, TableSyncConfig table, string name, CancellationToken ct)
        {
            lock (ReplacedPartitions)
            {
                return Task.FromResult<bool?>(!ReplacedPartitions.Any(x => x.TempPartition == name));
            }
        }

        public Task<string> CreateTemporaryPartitionAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            DateOnly partitionDay,
            CancellationToken ct)
        {
            return Task.FromResult($"tp_{partitionDay:yyyyMMdd}_fake");
        }

        public virtual Task ReplacePartitionWithTemporaryAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            DateOnly partitionDay,
            string temporaryPartitionName,
            CancellationToken ct)
        {
            lock (ReplacedPartitions)
            {
                ReplacedPartitions.Add((partitionDay, temporaryPartitionName));
            }
            return Task.CompletedTask;
        }

        public virtual Task DropTemporaryPartitionIfExistsAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            string temporaryPartitionName,
            CancellationToken ct) => Task.CompletedTask;

        public virtual Task RefreshMaterializedViewsAsync(
            DorisSinkConfig sink,
            IReadOnlyList<string> materializedViews,
            CancellationToken ct)
        {
            lock (RefreshedMvs)
            {
                RefreshedMvs.AddRange(materializedViews);
            }
            return Task.CompletedTask;
        }

        public virtual Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(DorisSinkConfig sink, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>([
                new("dws_mes_order_wide", sink.Database, "NORMAL", true, "AUTO", "SUCCESS", DateTimeOffset.UtcNow.ToString("O"), null, null)
            ]);

        public virtual Task ExecuteWideTableCommandAsync(DorisSinkConfig sink, WideTableConfig definition, CancellationToken ct) => Task.CompletedTask;

        public Task DropMaterializedViewIfExistsAsync(DorisSinkConfig sink, string materializedViewName, CancellationToken ct) => Task.CompletedTask;

        public Task<WideTablePreviewResult> PreviewWideTableAsync(DorisSinkConfig sink, string wideTableName, int limit, CancellationToken ct) =>
            Task.FromResult(new WideTablePreviewResult(wideTableName, [], []));
    }
}
