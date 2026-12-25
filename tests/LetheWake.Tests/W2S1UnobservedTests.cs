using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

public sealed class W2S1UnobservedTests
{
    private const string Unobserved = "source_capability_unobserved";
    private const long Baseline = 3100;

    [Theory]
    [InlineData(null, false)]
    [InlineData(PreflightOperation.SyncIncremental, true)]
    [InlineData(PreflightOperation.ScheduledSync, true)]
    public async Task UnknownProbeBlocksAdmission(PreflightOperation? preflight, bool existingCheckpoint)
    {
        var directory = Directory.CreateTempSubdirectory("lw-s1u-admission-");
        var db = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: Baseline);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            if (existingCheckpoint)
                await store.InitializeCheckpointAsync(identity, W1Fix06Facts.Checkpoint(Baseline), false, default);

            var before = await W1Fix02QDb.SnapshotAsync(db);
            var log = new W1Fix02QEventLog();
            var source = NewSource(log, SourceCapabilityFacts.Unknown);
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log));
            if (preflight is { } operation)
            {
                var result = await engine.PreflightAsync(config, table, operation, default);
                Assert.True(result.IsBlocked);
                Assert.Equal(Unobserved, result.PrimaryBlockerCode);
            }

            ISyncEngineService entry = engine;
            var report = await entry.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            AssertRejectedBeforeTransfer(report, source, sink, log);
            Assert.Equal(existingCheckpoint ? (long?)Baseline : null,
                (await store.GetCheckpointAsync(identity, default))?.LastSequence);
            W1Fix02QDb.AssertUnchangedExceptFailureAudit(before, await W1Fix02QDb.SnapshotAsync(db), 1);
        }
        finally
        {
            TestDatabase.Release(db);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task UnknownProbeDoesNotImportAnAttestedLegacyWatermark()
    {
        var directory = Directory.CreateTempSubdirectory("lw-s1u-legacy-");
        var db = Path.Combine(directory.FullName, "state.db");
        try
        {
            var original = W1Fix02QConfig.Mlog(db, initialSequence: null);
            var table = original.Tables.Single() with { LegacyMappingHash = TablePlan.Create(original, original.Tables.Single()).MappingHash };
            var config = original with { Tables = [table] };
            var identity = TablePlan.Create(config, table).Identity;
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var legacy = new SyncWatermark(null, Baseline, DateTimeOffset.UtcNow.AddDays(-2));
            await store.SaveWatermarkAsync(config.ProjectName, table.Name, legacy, default);
            var log = new W1Fix02QEventLog();
            var source = NewSource(log, SourceCapabilityFacts.Unknown);
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log));

            ISyncEngineService entry = engine;
            var report = await entry.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            AssertRejectedBeforeTransfer(report, source, sink, log);
            Assert.Null(await store.GetCheckpointAsync(identity, default));
            Assert.Equal(legacy, await store.GetLegacyCheckpointAsync(config.ProjectName, table.Name, default));
        }
        finally
        {
            TestDatabase.Release(db);
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData("top")]
    [InlineData("mlog")]
    [InlineData("time")]
    public async Task LossOfCapabilityAtCommitPreservesVerifiedEvidenceAndCheckpoint(string markerLocation)
    {
        var directory = Directory.CreateTempSubdirectory("lw-s1u-commit-");
        var db = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: Baseline);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var checkpoint = W1Fix06Facts.Checkpoint(Baseline);
            await store.InitializeCheckpointAsync(identity, checkpoint, false, default);

            var log = new W1Fix02QEventLog();
            var healthy = W1Fix02QFacts.KnownSafeStart(Baseline, Baseline + 20);
            var loss = markerLocation switch
            {
                "mlog" => healthy with { Mlog = new SourceMlogSequenceFacts { BlockerCode = Unobserved } },
                "time" => healthy with { TimeBoundary = new SourceTimeBoundaryFacts { BlockerCode = Unobserved } },
                _ => SourceCapabilityFacts.Unknown
            };
            var source = NewSource(log, healthy);
            var sink = new W1Fix02QSink(log) { OnPut = _ => source.Facts = loss };
            var engine = new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log));

            ISyncEngineService entry = engine;
            var report = await entry.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            Assert.False(report.Succeeded);
            Assert.Equal(Unobserved, report.ErrorMessage);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(1, source.IncrementalReads);
            Assert.Single(sink.StreamLoads);
            Assert.True(log.LastIndex("probe") > log.LastIndex("put"));
            Assert.Equal(checkpoint, await store.GetCheckpointAsync(identity, default));
            Assert.Equal(-1, log.FirstIndex("progress:committed"));
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
            var batch = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
            Assert.Equal(BatchStage.Verified, batch.Stage);
            Assert.NotNull(batch.Receipt);
            Assert.Equal(1L, await W1Fix02QDb.CountAsync(db, "batch_evidence"));
            Assert.Equal(1L, await W1Fix02QDb.CountAsync(db, "batch_evidence_idempotency"));
        }
        finally
        {
            TestDatabase.Release(db);
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalDownstreamWorkRequiresObservedCapability(bool healthy)
    {
        var directory = Directory.CreateTempSubdirectory("lw-s1u-pending-");
        var db = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: Baseline);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var checkpoint = W1Fix06Facts.Checkpoint(Baseline);
            await store.InitializeCheckpointAsync(identity, checkpoint, false, default);
            // The untransformed built-in Oracle/Doris binding is null. The healthy control
            // drains these same operations to prove they have the valid current binding.
            var ack = new PendingOperation("old-ack", OperationKind.Acknowledge, table.SourceTable, Watermark: checkpoint);
            var refresh = new PendingOperation("old-refresh", OperationKind.Refresh, "dws_mes_order_wide");
            await store.SaveOperationAsync(identity, ack, default);
            await store.SaveOperationAsync(identity, refresh, default);
            var before = await store.GetPendingAsync(identity, default);
            var log = new W1Fix02QEventLog();
            var source = NewSource(log, healthy ? W1Fix02QFacts.KnownSafeStart(Baseline, Baseline + 20) : SourceCapabilityFacts.Unknown);
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log));

            if (!healthy)
            {
                foreach (var operation in new[] { PreflightOperation.RecoveryVerify, PreflightOperation.InspectReadOnly })
                    Assert.False((await engine.PreflightAsync(config, table, operation, default)).IsBlocked);
                Assert.Equal(0, source.AckCount);
                Assert.Empty(sink.RefreshedMvs);
                Assert.Equal(before, await store.GetPendingAsync(identity, default));
            }

            ISyncEngineService entry = engine;
            var report = await entry.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            if (healthy)
            {
                Assert.True(report.Succeeded, report.ErrorMessage);
                Assert.True(source.AckCount > 0);
                Assert.Contains("dws_mes_order_wide", sink.RefreshedMvs);
                Assert.DoesNotContain(await store.GetPendingAsync(identity, default), item => item.Id == ack.Id || item.Id == refresh.Id);
            }
            else
            {
                AssertRejectedBeforeTransfer(report, source, sink, log);
                Assert.Equal(checkpoint, await store.GetCheckpointAsync(identity, default));
                Assert.Equal(before, await store.GetPendingAsync(identity, default));
            }
        }
        finally
        {
            TestDatabase.Release(db);
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(PreflightOperation.SyncIncremental)]
    [InlineData(PreflightOperation.ScheduledSync)]
    public async Task RuntimeGateDistinguishesUnknownProbeFromNoProbe(PreflightOperation operation)
    {
        var directory = Directory.CreateTempSubdirectory("lw-s1u-runtime-gate-");
        var db = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: Baseline);
            var table = config.Tables.Single();
            var binding = ExecutionBindingFactory.Bind(config, table);
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            await store.InitializeCheckpointAsync(binding.Identity, W1Fix06Facts.Checkpoint(Baseline), false, default);
            using var registry = ConnectorRegistry.Create([], new W1Fix02QSink(new W1Fix02QEventLog()));
            var request = new SyncExecutionGateRequest
            {
                Config = config,
                Input = table,
                Output = table,
                TrustedBinding = binding,
                Provider = registry.Resolve("sink", BuiltInIds.Doris),
                Journal = store,
                Operation = operation
            };

            var unknown = await SyncExecutionGate.EvaluateBeforeOperationAsync(
                request with { SourceCapabilityFacts = SourceCapabilityFacts.Unknown }, default);
            Assert.True(unknown.IsBlocked);
            Assert.Equal(Unobserved, unknown.PrimaryBlockerCode);
            Assert.Contains(unknown.Checks, check => check.Code == Unobserved && check.BlocksOperation);

            var legacy = await SyncExecutionGate.EvaluateBeforeOperationAsync(
                request with { SourceCapabilityFacts = null }, default);
            Assert.False(legacy.IsBlocked);
            Assert.DoesNotContain(legacy.Checks, check => check.Code == Unobserved && check.BlocksOperation);
        }
        finally
        {
            TestDatabase.Release(db);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task LossOfCapabilityAtCommitBlocksEvenWhenNoRowsWereRead()
    {
        var directory = Directory.CreateTempSubdirectory("lw-s1u-empty-");
        var db = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = W1Fix02QConfig.Mlog(db, initialSequence: Baseline);
            var table = config.Tables.Single();
            var identity = TablePlan.Create(config, table).Identity;
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var checkpoint = W1Fix06Facts.Checkpoint(Baseline);
            await store.InitializeCheckpointAsync(identity, checkpoint, false, default);
            var log = new W1Fix02QEventLog();
            var source = new EmptySource();
            var sink = new W1Fix02QSink(log);
            var engine = new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log));

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            Assert.False(report.Succeeded);
            Assert.Equal(Unobserved, report.ErrorMessage);
            Assert.Equal(2, source.ProbeCount);
            Assert.Equal(1, source.IncrementalReads);
            Assert.Equal(checkpoint, await store.GetCheckpointAsync(identity, default));
            Assert.Empty(sink.StreamLoads);
            Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
            Assert.Equal(-1, log.FirstIndex("progress:committed"));
            Assert.Equal(0, source.AckCount);
            Assert.Empty(sink.RefreshedMvs);
        }
        finally
        {
            TestDatabase.Release(db);
            directory.Delete(true);
        }
    }

    private sealed class EmptySource : SyncEngineServiceTests.FakeSourceAdapter, ISourceCapabilityProbe
    {
        public int ProbeCount { get; private set; }
        public int IncrementalReads { get; private set; }

        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult(++ProbeCount == 1
                ? W1Fix02QFacts.KnownSafeStart(Baseline, Baseline)
                : SourceCapabilityFacts.Unknown);

        public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
            SourceConnectionConfig connection, TableSyncConfig table, SyncWatermark? watermark,
            [EnumeratorCancellation] CancellationToken ct)
        {
            IncrementalReads++;
            await Task.Yield();
            yield break;
        }
    }

    private static W1Fix02QSource NewSource(W1Fix02QEventLog log, SourceCapabilityFacts facts) => new(log)
    {
        Facts = facts,
        IncrementalSequences = [Baseline + 1]
    };

    private static void AssertRejectedBeforeTransfer(SyncRunReport report, W1Fix02QSource source,
        W1Fix02QSink sink, W1Fix02QEventLog log)
    {
        Assert.False(report.Succeeded);
        Assert.Equal(Unobserved, report.ErrorMessage);
        Assert.Equal(0, source.IncrementalReads);
        Assert.Equal(0, source.FullSplitReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Equal(0, source.AckCount);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Equal(-1, log.FirstIndex("progress:committed"));
    }
}
