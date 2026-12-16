using LetheWake.Contracts;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

public sealed class SqliteParallelWriterTests
{
    [Fact]
    public async Task ParallelWritersAndRepairCommitsNeverFailWithSqliteBusy()
    {
        var directory = Directory.CreateTempSubdirectory("lw-sqlite-parallel-");
        var dbPath = Path.Combine(directory.FullName, "state.db");
        try
        {
            var initial = new SqliteStateStore(dbPath);
            await initial.InitializeAsync(default);
            var day = new DateOnly(2026, 5, 1);
            var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
            var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
            var tasks = Enumerable.Range(0, 6).Select(worker => Task.Run(async () =>
            {
                try
                {
                    var store = new SqliteStateStore(dbPath);
                    await store.InitializeAsync(default);
                    for (var i = 0; i < 8; i++)
                    {
                        var table = $"t_{worker}_{i}";
                        await store.SaveWatermarkAsync("parallel", table,
                            new SyncWatermark(now.AddMinutes(i), worker * 100 + i, now), default);
                        await store.SaveSyncReportAsync(new SyncRunReport(table, SyncMode.Full, now, now.AddSeconds(1),
                            i + 1, i + 1, 1, 128, true), default);
                        await store.SaveInspectionReportAsync(new InspectionReport(table, day, day, now,
                            [], [], true), default);

                        var identity = new PipelineIdentity("parallel", $"pipe-{worker}-{i}", "mapping",
                            $"target-{worker}", table);
                        var operation = new PendingOperation($"op-{worker}-{i}", OperationKind.Repair,
                            "temporary", OperationState.Replacing, Day: day,
                            Expected: new PartitionFingerprint(day, i, i));
                        await store.SaveOperationAsync(identity, operation, default);
                        await store.CommitAsync(identity, new RunCommit(
                            new SyncRunReport(table, SyncMode.PartitionRebuild, now, now.AddSeconds(2),
                                i, i, 1, 64, true),
                            null, [], operation.Id, operation.Name), default);
                    }
                }
                catch (Exception ex)
                {
                    failures.Add(ex.Message);
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            Assert.Empty(failures);
            Assert.DoesNotContain(failures, message => message.Contains("SQLITE_BUSY", StringComparison.OrdinalIgnoreCase));
            var reports = await initial.GetRecentSyncReportsAsync(null, 200, default);
            Assert.Equal(96, reports.Count);
            var inspections = await initial.GetRecentInspectionReportsAsync(null, 200, default);
            Assert.Equal(48, inspections.Count);
            var verified = await initial.GetVerifiedRepairsAsync("parallel", default);
            Assert.Equal(48, verified.Count);
            for (var worker = 0; worker < 6; worker++)
            {
                var watermark = await initial.GetWatermarkAsync("parallel", $"t_{worker}_7", default);
                Assert.NotNull(watermark);
                Assert.Equal(worker * 100 + 7, watermark!.LastSequence);
                Assert.Empty(await initial.GetPendingAsync(
                    new PipelineIdentity("parallel", $"pipe-{worker}-7", "mapping",
                        $"target-{worker}", $"t_{worker}_7"), default));
            }
        }
        finally
        {
            TestDatabase.Release(dbPath);
            directory.Delete(recursive: true);
        }
    }
}