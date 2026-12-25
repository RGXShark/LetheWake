using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W2-R1 (P0): every dangerous partition mutation (manual rebuild, automatic heal, restart recovery)
/// must execute the same recovery + final-target readiness decision as preflight, while read-only
/// inspection stays untouched. These tests drive the real SyncEngineService with a real temporary
/// SQLite state store and a counting target readiness probe.
/// </summary>
public sealed class W2Fix01P04RepairTargetGateTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w2fix01-p04-");

    private string Db => Path.Combine(_directory.FullName, "state.db");
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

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

    private LetheWakeConfig NewConfig()
    {
        var config = CreateConfig(Db);
        var table = config.Tables.Single() with { BatchRowCount = 100 };
        return config with
        {
            Tables = [table],
            // One partition day in the hot window: the fake source/sink report exactly Today.
            Inspection = config.Inspection with { HotWindowDays = 1 }
        };
    }

    private async Task<SqliteStateStore> NewStoreAsync()
    {
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        return store;
    }

    private static ExecutionPlanBinding BindingFor(LetheWakeConfig config, TableSyncConfig table) =>
        ExecutionBindingFactory.CreateContext(config, table).Binding;

    private static TransferBatch OpenBatch(string label, string? temporaryPartition = null) =>
        new(label, "w2fix01-p04-run", SyncMode.Full, "w2fix01-p04-split", 0,
            "w2fix01-p04-digest-0123456789abcdef", 1, temporaryPartition, null, BatchStage.Dispatched);

    // ----- initial target refusal: manual rebuild and automatic heal (real engine) -------------------

    [Theory]
    [InlineData(TargetReadinessState.PermissionDenied, "target_permission_denied")]
    [InlineData(TargetReadinessState.TableMissing, "target_table_missing")]
    [InlineData(TargetReadinessState.SchemaMismatch, "target_key_order_mismatch")]
    public async Task ManualRebuild_TargetBlocker_StopsBeforeCreatePutReplaceRefresh(
        TargetReadinessState state, string expectedCode)
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget { State = state };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains(expectedCode, report.ErrorMessage);
        Assert.True(sink.Probes >= 1);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Theory]
    [InlineData(TargetReadinessState.PermissionDenied, "target_permission_denied")]
    [InlineData(TargetReadinessState.TableMissing, "target_table_missing")]
    [InlineData(TargetReadinessState.SchemaMismatch, "target_key_order_mismatch")]
    public async Task AutoHealInspection_TargetBlocker_StopsBeforeCreatePutReplaceRefresh(
        TargetReadinessState state, string expectedCode)
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget { State = state };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(report.Succeeded);
        Assert.Contains(expectedCode, report.ErrorMessage);
        Assert.True(sink.Probes >= 1);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(report.HealedPartitions);
        Assert.Empty(report.VerifiedPartitions ?? []);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    // ----- normal controls: the gate admits a ready target and the repair never self-locks ----------

    [Fact]
    public async Task ManualRebuild_ReadyTarget_SucceedsWithoutSelfLock()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.True(sink.Probes >= 2);
        Assert.Single(sink.Created);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    [Fact]
    public async Task AutoHealInspection_ReadyTarget_SucceedsWithoutSelfLock()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(Today, Assert.Single(report.Mismatches).PartitionDay);
        Assert.Equal(Today, Assert.Single(report.HealedPartitions));
        Assert.Equal(Today, Assert.Single(report.VerifiedPartitions ?? []));
        Assert.True(sink.Probes >= 2);
        Assert.Single(sink.Created);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    // ----- permission revoked after the first admission: stop before REPLACE, keep evidence --------

    [Fact]
    public async Task ManualRebuild_RevokedBeforeReplace_StopsBeforeReplaceAndPreservesPendingEvidence()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget();
        sink.AfterCreate = () => sink.State = TargetReadinessState.PermissionDenied;
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(report.Succeeded);
        Assert.Contains("target_permission_denied", report.ErrorMessage);
        Assert.Equal(2, sink.Probes);
        Assert.Equal(new[] { TargetReadinessState.Ready, TargetReadinessState.PermissionDenied },
            sink.ObservedStates);
        await AssertStoppedBeforeReplaceAsync(store, sink, identity, config.ProjectName);
    }

    [Fact]
    public async Task AutoHealInspection_RevokedBeforeReplace_StopsBeforeReplaceAndPreservesPendingEvidence()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget();
        sink.AfterCreate = () => sink.State = TargetReadinessState.PermissionDenied;
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(report.Succeeded);
        Assert.Contains("target_permission_denied", report.ErrorMessage);
        Assert.Equal(2, sink.Probes);
        Assert.Equal(new[] { TargetReadinessState.Ready, TargetReadinessState.PermissionDenied },
            sink.ObservedStates);
        Assert.Empty(report.HealedPartitions);
        await AssertStoppedBeforeReplaceAsync(store, sink, identity, config.ProjectName);
    }

    // ----- restart recovery: revoked target blocks the recovery swap, restored target completes it --

    [Fact]
    public async Task RestartRecovery_RevokedTarget_StopsBeforeReplace_ThenCompletesAfterPermissionRestored()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget();
        sink.AfterCreate = () => sink.State = TargetReadinessState.PermissionDenied;
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var failed = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(failed.Succeeded);
        Assert.Contains("target_permission_denied", failed.ErrorMessage);
        var tempName = Assert.Single(sink.Created);
        var loadsBefore = sink.StreamLoads.Count;
        var probesAfterFailure = sink.Probes;
        await AssertStoppedBeforeReplaceAsync(store, sink, identity, config.ProjectName);

        // Restart with the permission still revoked: the recovery gate must stop before REPLACE/Refresh.
        var revokedRestart = new SyncEngineService([new FakeSourceAdapter()], sink, store);
        var blocked = await revokedRestart.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(blocked.Succeeded);
        Assert.Contains("target_permission_denied", blocked.ErrorMessage);
        Assert.True(sink.Probes > probesAfterFailure);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Single(sink.Created);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        var pendingBlocked = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Repair, pendingBlocked.Kind);
        Assert.Equal(OperationState.Replacing, pendingBlocked.State);
        Assert.Equal(tempName, pendingBlocked.Name);
        var openBlocked = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Verified, openBlocked.Stage);
        Assert.Equal(tempName, openBlocked.TemporaryPartition);
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));

        // Permission restored: a fresh engine recovers the surviving temporary partition without
        // uploading again, revalidating the target before verification and before the swap.
        sink.State = TargetReadinessState.Ready;
        var probesBeforeRecovery = sink.Probes;
        var allowedRestart = new SyncEngineService([new FakeSourceAdapter()], sink, store);
        var recovered = await allowedRestart.RebuildPartitionAsync(config, table, Today, default);

        Assert.True(recovered.Succeeded, recovered.ErrorMessage);
        Assert.Equal(0, recovered.RowsLoaded);
        Assert.Equal(0, recovered.RowsRead);
        Assert.Equal(2, sink.Probes - probesBeforeRecovery);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Single(sink.Created);
        Assert.Equal(tempName, Assert.Single(sink.ReplacedPartitions).TempPartition);
        Assert.Single(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    // ----- read-only inspection stays independent of write readiness and ledger ownership -----------

    [Fact]
    public async Task ReadOnlyInspection_DeniedTargetAndOtherMappingOpenWork_StillReportsWithZeroProbeAndWrites()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var other = identity with { MappingHash = "w2fix01-p04-other-mapping-hash" };
        await store.RecordBatchAsync(other, OpenBatch("w2fix01-p04-other-mapping-batch"), default);
        var sink = new GateTarget { State = TargetReadinessState.PermissionDenied };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(report.Mismatches);
        Assert.Empty(report.HealedPartitions);
        Assert.Empty(report.VerifiedPartitions ?? []);
        Assert.Equal(0, sink.Probes);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(other, default));
    }

    // ----- autoHeal=true with zero mismatches still agrees with the InspectAutoHeal verdict ----------

    [Fact]
    public async Task AutoHealInspection_ZeroMismatchButDeniedTarget_StillBlocksWithAnExecutionProbe()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new GateTarget();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var healed = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
        Assert.True(healed.Succeeded, healed.ErrorMessage);
        var loadsBefore = sink.StreamLoads.Count;
        var createdBefore = sink.Created.Count;
        var replacedBefore = sink.ReplacedPartitions.Count;
        var refreshedBefore = sink.RefreshedMvs.Count;
        var probesBefore = sink.Probes;

        sink.State = TargetReadinessState.PermissionDenied;
        var denied = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(denied.Succeeded);
        Assert.Contains("target_permission_denied", denied.ErrorMessage);
        Assert.Empty(denied.Mismatches);
        Assert.Empty(denied.HealedPartitions);
        Assert.True(sink.Probes > probesBefore);
        Assert.Equal(createdBefore, sink.Created.Count);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Equal(replacedBefore, sink.ReplacedPartitions.Count);
        Assert.Equal(refreshedBefore, sink.RefreshedMvs.Count);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
    }

    // ----- another mapping's open work on the same target still blocks both dangerous entries ---------

    [Fact]
    public async Task OtherMappingOpenWorkOnSameTarget_AutoHealAndManualRebuild_BlockWithZeroWrites()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var other = identity with { MappingHash = "w2fix01-p04-other-mapping-hash" };
        await store.RecordBatchAsync(other, OpenBatch("w2fix01-p04-other-mapping-batch"), default);
        var sink = new GateTarget();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var automatic = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(automatic.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.MappingHasUnfinishedWork, automatic.ErrorMessage);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(other, default));

        var manual = await engine.RebuildPartitionAsync(config, table, Today, default);

        Assert.False(manual.Succeeded);
        Assert.Contains(RecoveryOperationGateCodes.MappingHasUnfinishedWork, manual.ErrorMessage);
        Assert.Equal(0, manual.RowsLoaded);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(other, default));
    }

    private static async Task AssertStoppedBeforeReplaceAsync(SqliteStateStore store, GateTarget sink,
        PipelineIdentity identity, string projectName)
    {
        Assert.Single(sink.Created);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetVerifiedRepairsAsync(projectName, default));

        var pending = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(OperationKind.Repair, pending.Kind);
        Assert.Equal(OperationState.Replacing, pending.State);
        Assert.Equal(Today, pending.Day!.Value);
        Assert.Equal(sink.Created[0], pending.Name);
        Assert.Contains("target_permission_denied", pending.Error ?? string.Empty);

        var open = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Verified, open.Stage);
        Assert.Equal(pending.Name, open.TemporaryPartition);
        Assert.Contains(sink.StreamLoads, load => load.TemporaryPartition == pending.Name);
    }

    // ----- counting target: real ITargetReadinessProbe + controllable temporary partitions ----------

    private sealed class GateTarget : FakeDorisSink, ITargetReadinessProbe, INamedPartitionSink
    {
        private readonly HashSet<string> _temporary = new(StringComparer.Ordinal);

        public TargetReadinessState State { get; set; } = TargetReadinessState.Ready;
        public int Probes { get; private set; }
        public List<TargetReadinessState> ObservedStates { get; } = [];
        public List<string> Created { get; } = [];
        public List<string> Dropped { get; } = [];
        public Action? AfterCreate { get; set; }

        public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(DorisSinkConfig sink, TableSyncConfig table,
            TableSchema? expectedSchema, CancellationToken ct)
        {
            Probes++;
            ObservedStates.Add(State);
            return Task.FromResult(Facts(State));
        }

        public Task CreateNamedPartitionAsync(DorisSinkConfig sink, TableSyncConfig table, DateOnly day,
            string name, CancellationToken ct)
        {
            Assert.True(_temporary.Add(name));
            Created.Add(name);
            AfterCreate?.Invoke();
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<PartitionFingerprint>> ComputeTemporaryFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly day, string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>(
                _temporary.Contains(name) ? [new PartitionFingerprint(day, 100, 1000m)] : []);

        public override Task<bool?> TemporaryPartitionExistsAsync(DorisSinkConfig sink, TableSyncConfig table,
            string name, CancellationToken ct) =>
            Task.FromResult<bool?>(_temporary.Contains(name));

        public override Task ReplacePartitionWithTemporaryAsync(DorisSinkConfig sink, TableSyncConfig table,
            DateOnly partitionDay, string temporaryPartitionName, CancellationToken ct)
        {
            Assert.True(_temporary.Remove(temporaryPartitionName));
            return base.ReplacePartitionWithTemporaryAsync(sink, table, partitionDay, temporaryPartitionName, ct);
        }

        public override Task DropTemporaryPartitionIfExistsAsync(DorisSinkConfig sink, TableSyncConfig table,
            string temporaryPartitionName, CancellationToken ct)
        {
            _temporary.Remove(temporaryPartitionName);
            Dropped.Add(temporaryPartitionName);
            return Task.CompletedTask;
        }

        private static TargetReadinessFacts Facts(TargetReadinessState state) => state switch
        {
            TargetReadinessState.Ready => new TargetReadinessFacts
            {
                State = TargetReadinessState.Ready,
                Code = "target_ready",
                WritePrivilegeVerified = true
            },
            TargetReadinessState.TableMissing => new TargetReadinessFacts
            {
                State = TargetReadinessState.TableMissing,
                Code = "target_table_missing",
                WritePrivilegeVerified = false
            },
            TargetReadinessState.SchemaMismatch => new TargetReadinessFacts
            {
                State = TargetReadinessState.SchemaMismatch,
                Code = "target_key_order_mismatch",
                WritePrivilegeVerified = true,
                SchemaMismatches =
                [
                    new TargetSchemaMismatchFact("ORDER_ID", "target_key_order_mismatch",
                        "ORDER_ID", "ORDER_ID,CREATE_TIME")
                ]
            },
            TargetReadinessState.PermissionDenied => new TargetReadinessFacts
            {
                State = TargetReadinessState.PermissionDenied,
                Code = "target_permission_denied",
                WritePrivilegeVerified = false
            },
            _ => new TargetReadinessFacts
            {
                State = state,
                Code = "target_probe_failed"
            }
        };
    }
}
