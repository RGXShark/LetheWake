using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-02 / 08 independent A-group acceptance. Real SyncEngineService + real SqliteStateStore
/// and synthetic source/sink doubles, run through the official RunTableSyncAsync entry. The
/// caller-side protected fields are rejected before any probe, read, PUT or state change; a
/// content-equal argument to an authoritative config is accepted; the four legal tunings still
/// apply; normal incremental continuation still works.
/// </summary>
public sealed class W1Fix02QBindingAcceptanceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix02q-bind-");

    public void Dispose()
    {
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string NewDb() => Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N") + ".db");

    private static async Task AssertRejectedWithoutStateChangeAsync(
        LetheWakeConfig config,
        TableSyncConfig argument,
        string expectedField,
        string? secret = null)
    {
        var db = config.StateDbPath;
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);
        var before = await W1Fix02QDb.SnapshotAsync(db);
        var log = new W1Fix02QEventLog();
        var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.KnownSafeStart() };
        var sink = new W1Fix02QSink(log);

        var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
            .RunTableSyncAsync(config, argument, SyncMode.Full, default);

        var after = await W1Fix02QDb.SnapshotAsync(db);
        var error = report.ErrorMessage ?? string.Empty;
        Assert.False(report.Succeeded, "stale caller table unexpectedly succeeded: " + error);
        Assert.Contains("execution_binding_stale_table", error, StringComparison.Ordinal);
        Assert.Contains(expectedField, error, StringComparison.Ordinal);
        if (secret is not null)
        {
            Assert.DoesNotContain(secret, error, StringComparison.Ordinal);
        }

        Assert.Equal(0, source.ProbeCount);
        Assert.Equal(0, source.FullSplitReads);
        Assert.Equal(0, source.DescribeCount);
        Assert.Equal(0, source.AckCount);
        Assert.Equal(0, sink.StreamLoads.Count);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Equal(0, log.Count("put"));
        Assert.Null(await store.GetWatermarkAsync(config.ProjectName, argument.Name, default));
        W1Fix02QDb.AssertUnchangedExceptFailureAudit(before, after, 1);
        W1Fix02QDb.AssertNoStatePollution(after);
    }

    [Fact]
    public async Task W1Fix02Q_SchemaPin_StaleArgumentClearsPin_Rejected_ZeroPuts_SqliteUnchanged()
    {
        var db = NewDb();
        try
        {
            var pin = "v2:" + new string('a', 64);
            var cfg = W1Fix02QConfig.Mlog(db);
            var frozen = cfg.Tables.Single() with { ExpectedSchemaFingerprint = pin };
            cfg = cfg with { Tables = [frozen] };
            var old = frozen with { ExpectedSchemaFingerprint = null };

            await AssertRejectedWithoutStateChangeAsync(cfg, old, "ExpectedSchemaFingerprint", pin);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_SchemaPin_TamperedArgument_Rejected_ZeroPuts_SqliteUnchanged()
    {
        var db = NewDb();
        try
        {
            var pin = "v2:" + new string('a', 64);
            var tampered = "v2:" + new string('b', 64);
            var cfg = W1Fix02QConfig.Mlog(db);
            var frozen = cfg.Tables.Single() with { ExpectedSchemaFingerprint = pin };
            cfg = cfg with { Tables = [frozen] };
            var other = frozen with { ExpectedSchemaFingerprint = tampered };

            await AssertRejectedWithoutStateChangeAsync(cfg, other, "ExpectedSchemaFingerprint", tampered);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_SchemaPin_AuthoritySyncedMatchingPin_Succeeds()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db);
            var table = cfg.Tables.Single() with { ExpectedSchemaFingerprint = "fake-fp" };
            cfg = cfg with { Tables = [table] };
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.KnownSafeStart() };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.True(source.DescribeCount > 0);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(3, sink.StreamLoads.Count);
            var watermark = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
            Assert.Equal(9000L, watermark?.LastSequence);
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
            Assert.Equal(0, source.AckCount);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_SchemaPin_AuthoritySyncedJsonRoundTripCopy_Succeeds()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db);
            var table = cfg.Tables.Single() with { ExpectedSchemaFingerprint = "fake-fp" };
            cfg = cfg with { Tables = [table] };
            var json = JsonSerializer.Serialize(table);
            var copy = JsonSerializer.Deserialize<TableSyncConfig>(json)!;
            Assert.NotSame(table, copy);
            Assert.Equal(json, JsonSerializer.Serialize(copy));
            Assert.Equal(table.ExpectedSchemaFingerprint, copy.ExpectedSchemaFingerprint);

            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.KnownSafeStart() };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, copy, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(9000L, (await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default))?.LastSequence);
            Assert.Equal(3, sink.StreamLoads.Count);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_InitialSequence_StaleArgument9009_Rejected_ZeroPuts_SqliteUnchanged()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var frozen = cfg.Tables.Single();
            Assert.Equal(9000L, frozen.InitialSequence);
            var stale = frozen with { InitialSequence = 9009 };

            await AssertRejectedWithoutStateChangeAsync(cfg, stale, "InitialSequence", "9009");
            Assert.Equal(9000L, cfg.Tables.Single().InitialSequence);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Theory]
    [InlineData("ExpectedSchemaFingerprint")]
    [InlineData("LegacyMappingHash")]
    [InlineData("Initialization")]
    [InlineData("InitialTime")]
    [InlineData("InitialSequence")]
    [InlineData("LookbackSeconds")]
    [InlineData("MlogMaxBatchRows")]
    public async Task W1Fix02Q_ProtectedBoundaryField_OldShapeOrOverrideByCaller_Rejected(string field)
    {
        var db = NewDb();
        try
        {
            const string legacy = "attested-legacy-hash";
            var pin = "v2:" + new string('a', 64);
            var cfg = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var frozen = cfg.Tables.Single() with
            {
                ExpectedSchemaFingerprint = pin,
                LegacyMappingHash = legacy,
                Initialization = InitializationMode.FromSequence,
                InitialTime = DateTimeOffset.UnixEpoch,
                LookbackSeconds = 33,
                MlogMaxBatchRows = 1234
            };
            cfg = cfg with { Tables = [frozen] };
            var stale = field switch
            {
                "ExpectedSchemaFingerprint" => frozen with { ExpectedSchemaFingerprint = null },
                "LegacyMappingHash" => frozen with { LegacyMappingHash = null },
                "Initialization" => frozen with { Initialization = InitializationMode.FromNow },
                "InitialTime" => frozen with { InitialTime = null },
                "InitialSequence" => frozen with { InitialSequence = 9009 },
                "LookbackSeconds" => frozen with { LookbackSeconds = 120 },
                "MlogMaxBatchRows" => frozen with { MlogMaxBatchRows = 200_000 },
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            };
            var secret = field switch
            {
                "ExpectedSchemaFingerprint" => pin,
                "LegacyMappingHash" => legacy,
                "InitialSequence" => "9009",
                _ => null
            };

            await AssertRejectedWithoutStateChangeAsync(cfg, stale, field, secret);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Theory]
    [InlineData("ExpectedSchemaFingerprint")]
    [InlineData("LegacyMappingHash")]
    [InlineData("Initialization")]
    [InlineData("InitialTime")]
    [InlineData("InitialSequence")]
    [InlineData("LookbackSeconds")]
    [InlineData("MlogMaxBatchRows")]
    public async Task W1Fix02Q_ProtectedBoundaryField_ReverseInjectionFromDefaultShape_Rejected(string field)
    {
        var db = NewDb();
        try
        {
            var defaultCfg = W1Fix02QConfig.Mlog(db, initialSequence: null);
            var frozen = defaultCfg.Tables.Single();
            var stale = field switch
            {
                "ExpectedSchemaFingerprint" => frozen with { ExpectedSchemaFingerprint = "v2:" + new string('c', 64) },
                "LegacyMappingHash" => frozen with { LegacyMappingHash = "attested-legacy-hash" },
                "Initialization" => frozen with { Initialization = InitializationMode.FromTime },
                "InitialTime" => frozen with { InitialTime = DateTimeOffset.UnixEpoch },
                "InitialSequence" => frozen with { InitialSequence = 9009 },
                "LookbackSeconds" => frozen with { LookbackSeconds = 60 },
                "MlogMaxBatchRows" => frozen with { MlogMaxBatchRows = 100 },
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            };

            await AssertRejectedWithoutStateChangeAsync(defaultCfg, stale, field);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_AuthoritativeConfigChange_ContentEqualArgument_Succeeds()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var authoritative = cfg.Tables.Single() with
            {
                ExpectedSchemaFingerprint = "fake-fp",
                Initialization = InitializationMode.FromSequence,
                InitialTime = DateTimeOffset.UnixEpoch,
                LookbackSeconds = 33,
                MlogMaxBatchRows = 1234
            };
            cfg = cfg with { Tables = [authoritative] };
            var copy = JsonSerializer.Deserialize<TableSyncConfig>(
                JsonSerializer.Serialize(authoritative))!;
            Assert.NotSame(authoritative, copy);

            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.KnownSafeStart() };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, copy, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.True(source.DescribeCount > 0);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(3, sink.StreamLoads.Count);
            Assert.Equal(9000L, (await store.GetWatermarkAsync(cfg.ProjectName, authoritative.Name, default))?.LastSequence);
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Theory]
    [InlineData("BatchRowCount")]
    [InlineData("WriteParallelism")]
    [InlineData("Parallelism")]
    [InlineData("MaxBatchBytes")]
    public async Task W1Fix02Q_LegalTuning_EachFieldFromCaller_StillSucceedsAndIsApplied(string field)
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db);
            var frozen = cfg.Tables.Single();
            var tuned = field switch
            {
                "BatchRowCount" => frozen with { BatchRowCount = 3 },
                "WriteParallelism" => frozen with { WriteParallelism = 1 },
                "Parallelism" => frozen with { Parallelism = 1 },
                "MaxBatchBytes" => frozen with { MaxBatchBytes = 1024 * 1024 },
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            };
            Assert.NotSame(frozen, tuned);
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.KnownSafeStart() };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, tuned, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.NotEmpty(sink.SeenTables);
            Assert.All(sink.SeenTables, seen =>
            {
                switch (field)
                {
                    case "BatchRowCount":
                        Assert.Equal(3, seen.BatchRowCount);
                        break;
                    case "WriteParallelism":
                        Assert.Equal(1, seen.WriteParallelism);
                        break;
                    case "Parallelism":
                        Assert.Equal(1, seen.Parallelism);
                        break;
                    case "MaxBatchBytes":
                        Assert.Equal(1024 * 1024, seen.MaxBatchBytes);
                        break;
                }
            });
            Assert.Equal(field == "BatchRowCount" ? 2 : 3, sink.StreamLoads.Count);
            Assert.Equal(9000L, (await store.GetWatermarkAsync(cfg.ProjectName, frozen.Name, default))?.LastSequence);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_LegalTuning_FourFieldsCombined_AppliedToBatchAndWriter()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db);
            var frozen = cfg.Tables.Single();
            var tuned = frozen with
            {
                BatchRowCount = 3,
                WriteParallelism = 1,
                Parallelism = 1,
                MaxBatchBytes = 1024 * 1024
            };
            Assert.NotSame(frozen, tuned);
            Assert.Equal(
                ExecutionBindingFactory.CreateContext(cfg, frozen).Binding.Identity,
                ExecutionBindingFactory.CreateContext(cfg, tuned).Binding.Identity);

            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log) { Facts = W1Fix02QFacts.KnownSafeStart() };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, tuned, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, sink.StreamLoads.Count);
            Assert.Equal(2, sink.SeenTables.Count);
            Assert.All(sink.SeenTables, seen =>
            {
                Assert.Equal(3, seen.BatchRowCount);
                Assert.Equal(1, seen.WriteParallelism);
                Assert.Equal(1, seen.Parallelism);
                Assert.Equal(1024 * 1024, seen.MaxBatchBytes);
            });
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(9000L, (await store.GetWatermarkAsync(cfg.ProjectName, frozen.Name, default))?.LastSequence);
            Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix02Q_ExistingCheckpoint_AndNormalIncrement_StillProgress()
    {
        var db = NewDb();
        try
        {
            var cfg = W1Fix02QConfig.Mlog(db, initialSequence: 9000);
            var table = cfg.Tables.Single();
            var log = new W1Fix02QEventLog();
            var source = new W1Fix02QSource(log)
            {
                Facts = W1Fix02QFacts.KnownSafeStart(9000, 9010),
                IncrementalSequences = [9001, 9002, 9003, 9004, 9005, 9006, 9007, 9008, 9009, 9010]
            };
            var sink = new W1Fix02QSink(log);
            var store = new SqliteStateStore(db);
            var engine = new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log));

            var full = await engine.RunTableSyncAsync(cfg, table, SyncMode.Full, default);
            Assert.True(full.Succeeded, full.ErrorMessage);
            var afterFull = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
            Assert.Equal(9000L, afterFull?.LastSequence);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(3, sink.StreamLoads.Count);

            var incremental = await engine.RunTableSyncAsync(cfg, table, SyncMode.Incremental, default);
            var afterIncremental = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
            Assert.True(incremental.Succeeded, incremental.ErrorMessage);
            Assert.NotNull(afterIncremental);
            Assert.Equal(9010L, afterIncremental!.LastSequence);
            Assert.Equal(afterIncremental, await new SqliteStateStore(db)
                .GetWatermarkAsync(cfg.ProjectName, table.Name, default));
            Assert.True(source.IncrementalReads > 0);
            Assert.Equal(4, source.ProbeCount); // full: pre-scan + commit recheck = 2; incremental: admission probe + commit recheck = 2 (W2-S1)
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }
}
