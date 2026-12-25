using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix02 / B group (05): before the watermark commit, an MLOG run with a capability probe must
/// obtain fresh source facts (after the write results were verified) and revalidate the original
/// admitted boundary against them. These tests drive the real SyncEngineService against a real
/// temporary SqliteStateStore and record the observable event order (probe / read / put /
/// progress / refresh) so "fresh facts observed after the writes were verified" can be told apart
/// from "the same pre-scan request adjudicated twice".
/// </summary>
public sealed class W1Fix02A05MlogRevalidationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix02a05-");
    private readonly ITestOutputHelper _output;

    public W1Fix02A05MlogRevalidationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private string Db => Path.Combine(_directory.FullName, "state.db");

    public void Dispose()
    {
        TestDatabase.Release(Db);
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

    [Fact]
    public async Task Revalidation_ChangeAtPut_BlocksWithFreshFacts_AndKeepsEvidence()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var source = new RecordingProbeSource(inner, log);
        var sink = new RecordingSink(inner, log, W1Fix06Facts.MissingSequence());
        var store = new SqliteStateStore(Db);
        var engine = new SyncEngineService([source], sink, store, progress: new RecordingProgress(log));

        var report = await engine.RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        var events = log.Snapshot();
        var watermark = await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default);
        var open = await store.GetOpenBatchesAsync(identity, default);
        var pending = await store.GetPendingAsync(identity, default);
        var note = $"probes={inner.ProbeCount}, puts={sink.StreamLoads.Count}, saved={watermark?.LastSequence}, " +
                   $"error={report.ErrorMessage}, events={string.Join(",", events)}";
        _output.WriteLine(note);

        Assert.True(!report.Succeeded, note);
        Assert.Contains("mlog_", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Equal(0, inner.AckCount);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Null(watermark);
        Assert.Equal(3, open.Count);
        Assert.All(open, batch => Assert.Equal(BatchStage.Verified, batch.Stage));
        Assert.All(open, batch => Assert.NotNull(batch.Receipt));
        Assert.Equal(sink.StreamLoads.Select(load => load.Label), open.Select(batch => batch.Label));
        Assert.Empty(pending);
        Assert.Equal(2, Count(events, "probe"));
        Assert.True(LastIndex(events, "probe") > LastIndex(events, "progress:visible"), note);
        Assert.DoesNotContain("progress:committed", events);
        Assert.DoesNotContain("refresh", events);
    }

    [Fact]
    public async Task Revalidation_StableFacts_ProbesAgain_AndCommitsAdmittedBoundary()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var source = new RecordingProbeSource(inner, log);
        var sink = new RecordingSink(inner, log);
        var store = new SqliteStateStore(Db);
        var engine = new SyncEngineService([source], sink, store, progress: new RecordingProgress(log));

        var report = await engine.RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        var events = log.Snapshot();
        var saved = await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default);
        var note = $"probes={inner.ProbeCount}, saved={saved?.LastSequence}, error={report.ErrorMessage}, " +
                   $"events={string.Join(",", events)}";
        _output.WriteLine(note);

        Assert.True(report.Succeeded, note);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Equal(9000, saved?.LastSequence);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
        Assert.Equal(2, Count(events, "probe"));
        Assert.True(LastIndex(events, "probe") > LastIndex(events, "progress:visible"), note);
        Assert.True(LastIndex(events, "progress:committed") > LastIndex(events, "probe"), note);
    }

    [Fact]
    public async Task Revalidation_HigherMaxObservedAfterWrites_KeepsAdmittedBoundary()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart(9000, 9010) };
        var source = new RecordingProbeSource(inner, log);
        // Normal append activity: after the writes the log has grown to max 9050 while the
        // proven safe start is still 9000. The commit must keep the admitted 9000, never 9050.
        var sink = new RecordingSink(inner, log, W1Fix06Facts.KnownSafeStart(9000, 9050));
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store).RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        var saved = await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default);
        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; saved={saved?.LastSequence}; " +
                          $"error={report.ErrorMessage}");
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Equal(9000, saved?.LastSequence);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
    }

    [Fact]
    public async Task Revalidation_LateLowerSequenceAfterWrites_BlocksBelowAdmittedBoundary()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart(9000, 9010) };
        var source = new RecordingProbeSource(inner, log);
        // A lower sequence (8999) becomes visible only after the writes: the previously admitted
        // probe-proven boundary 9000 cannot be committed on top of a reopened lower prefix.
        var sink = new RecordingSink(inner, log, W1Fix06Facts.KnownSafeStart(8999, 9010));
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store).RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; error={report.ErrorMessage}");
        Assert.False(report.Succeeded);
        Assert.Contains("mlog_late_commit_below_boundary", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default));
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Equal(0, inner.AckCount);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Equal(3, (await store.GetOpenBatchesAsync(identity, default)).Count);
    }

    [Fact]
    public async Task Revalidation_RoleSwitchAfterWrites_BlocksWithRoleCode()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var log = new EventLog();
        var initial = W1Fix06Facts.KnownSafeStart();
        var inner = new W1Fix06ProbeSource { Facts = initial };
        var source = new RecordingProbeSource(inner, log);
        var switched = initial with
        {
            TimeBoundary = initial.TimeBoundary with { DatabaseRole = SourceDatabaseRole.PhysicalStandby }
        };
        var sink = new RecordingSink(inner, log, switched);
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store).RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; error={report.ErrorMessage}");
        Assert.False(report.Succeeded);
        Assert.Contains("mlog_source_role_changed", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default));
        Assert.Empty(sink.RefreshedMvs);
        Assert.Equal(3, sink.StreamLoads.Count);
    }

    [Fact]
    public async Task Revalidation_AfterBlock_RestartWithRecoveredFacts_DoesNotResendVerifiedBatches()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var source = new RecordingProbeSource(inner, log);
        var sink = new RecordingSink(inner, log, W1Fix06Facts.MissingSequence());
        var store = new SqliteStateStore(Db);

        var first = await new SyncEngineService([source], sink, store, progress: new RecordingProgress(log))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        Assert.False(first.Succeeded, $"first run should be blocked, error={first.ErrorMessage}");
        var labels = sink.StreamLoads.Select(load => load.Label).ToArray();
        Assert.Equal(3, labels.Length);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default));

        // The source recovers. A brand new engine and a fresh store handle run the same full scan.
        inner.Facts = W1Fix06Facts.KnownSafeStart();
        var second = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        var saved = await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default);
        _output.WriteLine($"first={first.ErrorMessage}; second={second.ErrorMessage}; probes={inner.ProbeCount}; " +
                          $"puts={sink.StreamLoads.Count}; saved={saved?.LastSequence}; labels={string.Join("|", labels)}");
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.Equal(labels, sink.StreamLoads.Select(load => load.Label));
        Assert.Equal(4, inner.ProbeCount);
        Assert.Equal(9000, saved?.LastSequence);
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
    }

    [Fact]
    public async Task Revalidation_ProbeTimeout_BlocksWithSanitizedCode_AndDoesNotCommit()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var identity = TablePlan.Create(cfg, t).Identity;
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var source = new RecordingProbeSource(inner, log)
        {
            OnProbe = probe =>
            {
                if (probe == 2)
                {
                    inner.ProbeFailure = new TimeoutException("secret detail that must not reach the report");
                }

                return Task.CompletedTask;
            }
        };
        var sink = new RecordingSink(inner, log);
        var store = new SqliteStateStore(Db);
        var report = await new SyncEngineService([source], sink, store).RunTableSyncAsync(cfg, t, SyncMode.Full, default);
        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; error={report.ErrorMessage}");

        Assert.False(report.Succeeded);
        Assert.Contains("mlog_revalidation_probe_timeout", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, inner.ProbeCount);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default));
        Assert.Equal(0, inner.AckCount);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Equal(3, (await store.GetOpenBatchesAsync(identity, default)).Count);
    }

    [Fact]
    public async Task Revalidation_ProbeCallerCancellation_IsRethrown_WithoutCommit()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        using var cts = new CancellationTokenSource();
        var source = new RecordingProbeSource(inner, log)
        {
            OnProbe = probe =>
            {
                if (probe == 2)
                {
                    cts.Cancel();
                    inner.ProbeFailure = new OperationCanceledException("caller cancelled", cts.Token);
                }

                return Task.CompletedTask;
            }
        };
        var sink = new RecordingSink(inner, log);
        var store = new SqliteStateStore(Db);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SyncEngineService([source], sink, store).RunTableSyncAsync(cfg, t, SyncMode.Full, cts.Token));
        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; cancelled={cts.IsCancellationRequested}");

        Assert.Equal(2, inner.ProbeCount);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default));
        Assert.Equal(0, inner.AckCount);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Equal(3, sink.StreamLoads.Count);
    }

    [Fact]
    public async Task Revalidation_ProbeAtCommit_KeepsLease_WithoutHoldingSqliteWriteGate()
    {
        var cfg = MlogConfig(Db);
        var t = cfg.Tables.Single();
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var gateFree = false;
        var leaseHeld = false;
        var callbackRan = false;
        var source = new RecordingProbeSource(inner, log)
        {
            OnProbe = async probe =>
            {
                if (probe != 2)
                {
                    return;
                }

                callbackRan = true;
                var probeStore = new SqliteStateStore(Db);
                using var gateTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                // A second connection taking the same per-database write gate would block while a
                // SQLite write transaction / short synchronous write lock is held by the engine.
                await probeStore.InitializeAsync(gateTimeout.Token);
                gateFree = true;
                var handle = await probeStore.TryAcquireTableLockAsync(cfg.ProjectName, t.Name, default);
                leaseHeld = handle is null;
                if (handle is not null)
                {
                    await handle.DisposeAsync();
                }
            }
        };
        var sink = new RecordingSink(inner, log);
        var report = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);
        _output.WriteLine($"probes={inner.ProbeCount}; callbackRan={callbackRan}; gateFree={gateFree}; leaseHeld={leaseHeld}");

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.True(callbackRan);
        Assert.True(gateFree);
        Assert.True(leaseHeld);
    }

    [Fact]
    public async Task FullUpdateTime_ProbeCapableSource_IsProbedOnce_NotTwice()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single();
        var log = new EventLog();
        var inner = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var source = new RecordingProbeSource(inner, log);
        var sink = new RecordingSink(inner, log);

        var report = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; error={report.ErrorMessage}");
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(1, inner.ProbeCount);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.NotNull(await new SqliteStateStore(Db).GetWatermarkAsync(cfg.ProjectName, t.Name, default));
    }

    [Fact]
    public async Task FullUpdateTime_MySqlConservativeUnknownFacts_LeaveLegacyBehaviour_NoExtraProbe()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single();
        var inner = new W1Fix06ProbeSource
        {
            Facts = SourceCapabilityFacts.Unknown with { BlockerCode = "mysql_capability_facts_unavailable" }
        };
        var log = new EventLog();
        var source = new RecordingProbeSource(inner, log);
        var sink = new RecordingSink(inner, log);

        var report = await new SyncEngineService([source], sink, new SqliteStateStore(Db))
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        _output.WriteLine($"probes={inner.ProbeCount}; puts={sink.StreamLoads.Count}; error={report.ErrorMessage}");
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(1, inner.ProbeCount);
        Assert.Equal(3, sink.StreamLoads.Count);
    }

    [Fact]
    public async Task FullMlog_LegacyAdapterWithoutProbe_ExplicitSequence_StillSucceeds()
    {
        var cfg = CreateConfig(Db);
        var t = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = 9000
        };
        cfg = cfg with { Tables = [t] };
        // FakeSourceAdapter does not implement ISourceCapabilityProbe: the legacy path must still be
        // admitted on the explicit InitialSequence and revalidated without any Oracle probe call.
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(cfg, t, SyncMode.Full, default);

        _output.WriteLine($"puts={sink.StreamLoads.Count}; error={report.ErrorMessage}");
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(9000, (await store.GetWatermarkAsync(cfg.ProjectName, t.Name, default))?.LastSequence);
        Assert.Equal(3, sink.StreamLoads.Count);
    }

    private static LetheWakeConfig MlogConfig(string db)
    {
        var cfg = CreateConfig(db);
        var table = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = null
        };
        return cfg with { Tables = [table] };
    }

    private static int Count(string[] events, string value) => events.Count(entry => entry == value);

    private static int LastIndex(string[] events, string value)
    {
        for (var i = events.Length - 1; i >= 0; i--)
        {
            if (events[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    private sealed class EventLog
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public void Add(string entry) => _entries.Enqueue(entry);

        public string[] Snapshot() => _entries.ToArray();
    }

    private sealed class RecordingProgress(EventLog log) : IProgressSink
    {
        public void Report(string table, string stage, long rows) => log.Add("progress:" + stage);
    }

    /// <summary>
    /// Delegating wrapper over the shared <see cref="W1Fix06ProbeSource"/> that records the
    /// callbacks the engine makes. <see cref="OnProbe"/> receives the 1-based probe ordinal.
    /// </summary>
    private sealed class RecordingProbeSource(W1Fix06ProbeSource inner, EventLog log) : ISourceAdapter, ISourceCapabilityProbe
    {
        public Func<int, Task>? OnProbe { get; init; }

        public SourceKind Kind => inner.Kind;

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) =>
            inner.TestConnectionAsync(connection, ct);

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct) =>
            inner.DescribeTableAsync(connection, table, ct);

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct) => inner.PlanFullSplitsAsync(connection, table, ct);

        public async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            log.Add("read:" + split.SplitId);
            await foreach (var row in inner.ReadSplitAsync(connection, table, split, ct).WithCancellation(ct))
            {
                yield return row;
            }
        }

        public async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark? watermark, [EnumeratorCancellation] CancellationToken ct)
        {
            log.Add("incremental-read");
            await foreach (var row in inner.ReadIncrementalAsync(connection, table, watermark, ct).WithCancellation(ct))
            {
                yield return row;
            }
        }

        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection, TableSyncConfig table,
            DateOnly partitionDay, CancellationToken ct) => inner.ReadPartitionAsync(connection, table, partitionDay, ct);

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            inner.ComputePartitionFingerprintsAsync(connection, table, fromDay, toDay, ct);

        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct)
        {
            log.Add("ack");
            return inner.AcknowledgeWatermarkAsync(connection, table, watermark, ct);
        }

        public async Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct)
        {
            log.Add("probe");
            if (OnProbe is not null)
            {
                await OnProbe(inner.ProbeCount + 1);
            }

            return await inner.ProbeCapabilityFactsAsync(connection, table, ct);
        }
    }

    private sealed class RecordingSink(W1Fix06ProbeSource inner, EventLog log, SourceCapabilityFacts? mutateFactsAfterPut = null)
        : FakeDorisSink
    {
        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression, string? temporaryPartitionName,
            CancellationToken ct)
        {
            log.Add("put");
            if (mutateFactsAfterPut is not null)
            {
                inner.Facts = mutateFactsAfterPut;
            }

            return base.WriteStreamLoadAsync(sink, table, payload, label, compression, temporaryPartitionName, ct);
        }

        public override Task RefreshMaterializedViewsAsync(DorisSinkConfig sink, IReadOnlyList<string> materializedViews,
            CancellationToken ct)
        {
            log.Add("refresh");
            return base.RefreshMaterializedViewsAsync(sink, materializedViews, ct);
        }

        public override Task ExecuteWideTableCommandAsync(DorisSinkConfig sink, WideTableConfig definition,
            CancellationToken ct)
        {
            log.Add("script");
            return base.ExecuteWideTableCommandAsync(sink, definition, ct);
        }
    }
}
