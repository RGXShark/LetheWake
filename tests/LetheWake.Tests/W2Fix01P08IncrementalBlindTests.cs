using System.Net;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 private blind inputs for W2-S1: project fx8s_blind_2d94, table step_line_fx8s, target
/// ods_step_line_fx8s, sequence baseline 10420, next sequence 10421. Direct, Web and the
/// CLI-daemon-shaped ISyncEngineService entry must all block before any business read/PUT.
/// </summary>
[Collection("Isolated credential home")]
public sealed class W2Fix01P08IncrementalBlindTests : IDisposable
{
    private const string HomeEnv = "LETHEWAKE_CREDENTIAL_HOME";
    private readonly string? _beforeHome = Environment.GetEnvironmentVariable(HomeEnv);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("lw-fx8s2d94-home-");

    public W2Fix01P08IncrementalBlindTests() => Environment.SetEnvironmentVariable(HomeEnv, _home.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HomeEnv, _beforeHome);
        try
        {
            _home.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string NewDb(string name) => Path.Combine(_home.FullName, name + "-" + Guid.NewGuid().ToString("N") + ".db");

    private static async Task<SqliteStateStore> SeedCheckpointAsync(string db, PipelineIdentity identity, long sequence)
    {
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);
        await store.InitializeCheckpointAsync(identity, W1Fix06Facts.Checkpoint(sequence), false, default);
        return store;
    }

    [Fact]
    public async Task PreflightThenDirect_MissingSequence_BlocksBeforeReadsPutsAndKeepsPrivateWatermark()
    {
        var db = NewDb("preflight-direct");
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 10420);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [10421]
            };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);

            var preflight = await engine.PreflightAsync(config, table, PreflightOperation.SyncIncremental, default);
            Assert.True(preflight.IsBlocked);
            Assert.Equal("mlog_sequence_column_missing", preflight.PrimaryBlockerCode);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(10420L, saved?.LastSequence);
            var events = log.Snapshot();
            Assert.Equal(2, events.Count(entry => entry == "probe"));
            Assert.Equal(-1, log.FirstIndex("incremental-read"));
            Assert.Equal(-1, log.FirstIndex("put"));
            Assert.Equal(-1, log.FirstIndex("ack"));
            Assert.Equal(-1, log.FirstIndex("refresh"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task DirectRunWithoutPreflight_MissingSequence_BlocksWithZeroReadsPutsAndProbeOnly()
    {
        var db = NewDb("direct");
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 10420);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [10421]
            };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Equal("mlog_sequence_column_missing", report.ErrorMessage);
            Assert.Equal(1, source.ProbeCount);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(0, source.AckCount);
            Assert.Equal(10420L, saved?.LastSequence);
            Assert.Equal(new[] { "probe" }, log.Snapshot());
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task NoInitialWatermark_MissingSequence_NeverCreatesSuccessfulStartingWatermark()
    {
        var db = NewDb("no-watermark");
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db, initialSequence: null);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [10421]
            };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(0, source.AckCount);
            Assert.Null(await store.GetCheckpointAsync(identity, default));
            Assert.Null(await store.GetWatermarkAsync(config.ProjectName, table.Name, default));
            Assert.Equal(new[] { "probe" }, log.Snapshot());
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task HealthyMlogIncremental_PrivateSequence_ProbesBeforeReadAndCommitAndAdvances()
    {
        var db = NewDb("healthy");
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 10420);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.KnownSafeStart(),
                IncrementalSequences = [10421]
            };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(1, source.IncrementalReads);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.Equal(1, source.AckCount);
            Assert.Equal(10421L, saved?.LastSequence);
            var events = log.Snapshot();
            Assert.True(log.FirstIndex("probe") < log.FirstIndex("incremental-read"));
            Assert.True(log.FirstIndex("incremental-read") < log.LastIndex("probe"));
            Assert.True(log.LastIndex("put") < log.LastIndex("probe"));
            Assert.Contains("ack", events);
            Assert.Contains("refresh", events);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task CapabilityLostAfterAdmission_MissingSequenceAtCommit_BlocksBeforeAckAndWatermark()
    {
        var db = NewDb("midflight");
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 10420);
            var log = new W1Fix02QEventLog();
            W1Fix02QSource? source = null;
            source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.KnownSafeStart(),
                IncrementalSequences = [10421],
                OnProbe = probe =>
                {
                    if (probe == 2)
                    {
                        source!.Facts = W1Fix02QFacts.MissingSequence();
                    }

                    return Task.CompletedTask;
                }
            };
            var sink = new W1Fix02QSink(log);
            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(2, source.ProbeCount);
            Assert.True(source.IncrementalReads > 0);
            Assert.NotEmpty(sink.StreamLoads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(10420L, saved?.LastSequence);
            Assert.True(log.FirstIndex("probe") < log.FirstIndex("incremental-read"));
            Assert.True(log.LastIndex("put") < log.LastIndex("probe"));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task SchedulerDaemonShapedEntry_MissingSequence_BlocksWithZeroReadsAndPuts()
    {
        var db = NewDb("scheduler");
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = await SeedCheckpointAsync(db, identity, 10420);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [10421]
            };
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store);
            ISyncEngineService schedulerEntry = engine;

            var scheduled = await engine.PreflightAsync(config, table, PreflightOperation.ScheduledSync, default);
            Assert.True(scheduled.IsBlocked);
            Assert.Equal("mlog_sequence_column_missing", scheduled.PrimaryBlockerCode);

            var report = await schedulerEntry.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            var saved = await store.GetCheckpointAsync(identity, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(10420L, saved?.LastSequence);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task RealWebSyncIncEntry_MissingSequence_BlocksZeroReadsPutsAndKeepsPrivateWatermark()
    {
        var db = NewDb("web");
        var hostDir = Path.Combine(_home.FullName, "web-host-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = W2Fix01P08Fixtures.MlogConfig(db);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.MissingSequence(),
                IncrementalSequences = [10421]
            };
            var sink = new W1Fix02QSink(log);
            await using var host = await W2Fix01P08WebHost.StartAsync(hostDir, config, [source], sink);
            await host.Store.InitializeAsync(default);
            await host.Store.InitializeCheckpointAsync(identity, W1Fix06Facts.Checkpoint(10420), false, default);

            var result = await host.PostAsync($"/api/tables/{table.Name}/sync-inc", new JsonObject());

            Assert.True(result.Status == HttpStatusCode.OK, $"HTTP {(int)result.Status}: {result.Text}");
            Assert.Contains("mlog_sequence_column_missing", result.Text, StringComparison.Ordinal);
            Assert.NotNull(result.Body);
            Assert.False(result.Body!["succeeded"]!.GetValue<bool>());
            Assert.Equal(0, source.IncrementalReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
            Assert.Equal(10420L, (await host.Store.GetCheckpointAsync(identity, default))?.LastSequence);
            Assert.Equal(-1, log.FirstIndex("incremental-read"));
            Assert.Equal(-1, log.FirstIndex("put"));
        }
        finally
        {
            TestDatabase.Release(db);
            try
            {
                if (Directory.Exists(hostDir))
                {
                    Directory.Delete(hostDir, true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
