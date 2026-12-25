using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 private blind acceptance for W2-R1 (target gate at dangerous repair entry points).
/// Private values are frozen in OUT/evidence/08/blind-inputs.private.md: project fx8r_blind_7b31,
/// table ship_lot_fx8r, target ods_ship_lot_fx8r, label fx8r7b31_other_map_open_01.
/// </summary>
public sealed class W2Fix01P08RepairGateBlindTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-fx8r7b31-");

    private string Db => Path.Combine(_directory.FullName, "state.db");
    private static DateOnly Today => W2Fix01P08Fixtures.Today;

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

    private LetheWakeConfig NewConfig() => W2Fix01P08Fixtures.RepairConfig(Db);

    private async Task<SqliteStateStore> NewStoreAsync()
    {
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        return store;
    }

    private static ExecutionPlanBinding BindingFor(LetheWakeConfig config, TableSyncConfig table) =>
        ExecutionBindingFactory.CreateContext(config, table).Binding;

    private static TransferBatch OpenBatch(string label, string? temporaryPartition = null) =>
        new(label, "run-fx8r7b31", SyncMode.Full, "split-fx8r7b31", 0,
            "digest-fx8r7b31-0123456789abcdef", 1, temporaryPartition, null, BatchStage.Dispatched);

    // ----- initial refusal must reach an execution probe and stop before every dangerous write ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialPermissionDenied_ManualAndAutoHeal_ZeroWritesWithExecutionProbe(bool manual)
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new W2Fix01P08GateTarget { FactsOverride = W2Fix01P08Facts.PermissionDenied };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        if (manual)
        {
            var report = await engine.RebuildPartitionAsync(config, table, Today, default);
            Assert.False(report.Succeeded);
            Assert.Contains("target_permission_denied", report.ErrorMessage);
        }
        else
        {
            var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
            Assert.False(report.Succeeded);
            Assert.Contains("target_permission_denied", report.ErrorMessage);
            Assert.Empty(report.HealedPartitions);
        }

        Assert.True(sink.Probes >= 1, "an execution-time target probe must be recorded");
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));
    }

    // ----- permission withdrawn after temporary creation must stop before REPLACE ------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokedAfterTemporaryCreate_ManualAndAutoHeal_StopsBeforeReplaceAndPreservesEvidence(
        bool manual)
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new W2Fix01P08GateTarget();
        sink.AfterCreate = () => sink.FactsOverride = W2Fix01P08Facts.PermissionDenied;
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        if (manual)
        {
            var report = await engine.RebuildPartitionAsync(config, table, Today, default);
            Assert.False(report.Succeeded);
            Assert.Contains("target_permission_denied", report.ErrorMessage);
        }
        else
        {
            var report = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
            Assert.False(report.Succeeded);
            Assert.Contains("target_permission_denied", report.ErrorMessage);
            Assert.Empty(report.HealedPartitions);
        }

        Assert.Equal(2, sink.Probes);
        Assert.Single(sink.Created);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));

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

    // ----- restart recovery with the permission still withdrawn, then restored exactly once -------

    [Fact]
    public async Task RestartRecovery_Revoked_StopsBeforeReplace_ThenRestoredCompletesExactlyOnce()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new W2Fix01P08GateTarget();
        sink.AfterCreate = () => sink.FactsOverride = W2Fix01P08Facts.PermissionDenied;
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var failed = await engine.RebuildPartitionAsync(config, table, Today, default);
        Assert.False(failed.Succeeded);
        Assert.Contains("target_permission_denied", failed.ErrorMessage);
        var tempName = Assert.Single(sink.Created);
        var loadsBefore = sink.StreamLoads.Count;
        var probesAfterFailure = sink.Probes;
        Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);

        var blockedRestart = new SyncEngineService([new FakeSourceAdapter()], sink, store);
        var blocked = await blockedRestart.RebuildPartitionAsync(config, table, Today, default);
        Assert.False(blocked.Succeeded);
        Assert.Contains("target_permission_denied", blocked.ErrorMessage);
        Assert.True(sink.Probes > probesAfterFailure);
        Assert.Equal(loadsBefore, sink.StreamLoads.Count);
        Assert.Single(sink.Created);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        var pendingBlocked = Assert.Single(await store.GetPendingAsync(identity, default));
        Assert.Equal(tempName, pendingBlocked.Name);
        var openBlocked = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
        Assert.Equal(BatchStage.Verified, openBlocked.Stage);
        Assert.Equal(tempName, openBlocked.TemporaryPartition);
        Assert.Empty(await store.GetVerifiedRepairsAsync(config.ProjectName, default));

        sink.FactsOverride = W2Fix01P08Facts.Ready;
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

    // ----- another mapping's unresolved work on the same physical target blocks both entries ------

    [Fact]
    public async Task CrossMappingOpenWorkOnSameTarget_ManualAndAutoHeal_BlockWithZeroWrites()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var other = identity with
        {
            PipelineId = "ship_lot_fx8r-alt-7b31",
            MappingHash = "fx8r7b31-other-mapping-hash"
        };
        Assert.Equal(identity.TargetKey, other.TargetKey);
        Assert.NotEqual(identity.MappingHash, other.MappingHash);
        await store.RecordBatchAsync(other, OpenBatch("fx8r7b31_other_map_open_01"), default);
        var sink = new W2Fix01P08GateTarget();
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
        var retained = Assert.Single(await store.GetOpenBatchesAsync(other, default));
        Assert.Equal("fx8r7b31_other_map_open_01", retained.Label);
        Assert.Equal(BatchStage.Dispatched, retained.Stage);
    }

    // ----- read-only inspection must stay usable even when the target denies writes ----------------

    [Fact]
    public async Task ReadOnlyInspection_WithDeniedTargetAndCrossMappingOpenWork_ReportsWithZeroProbesAndWrites()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var other = identity with { MappingHash = "fx8r7b31-other-mapping-hash" };
        await store.RecordBatchAsync(other, OpenBatch("fx8r7b31_other_map_open_01"), default);
        var sink = new W2Fix01P08GateTarget { FactsOverride = W2Fix01P08Facts.PermissionDenied };
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var report = await engine.RunInspectionAsync(config, table, autoHealOverride: false, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(report.Mismatches);
        Assert.Empty(report.HealedPartitions);
        Assert.Equal(0, sink.Probes);
        Assert.Empty(sink.Created);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Single(await store.GetOpenBatchesAsync(other, default));
    }

    // ----- autoHeal=true with zero differences still checks the denied target -----------------------

    [Fact]
    public async Task AutoHeal_ZeroDifferencesButDeniedTarget_StillUsesAnExecutionProbe()
    {
        var config = NewConfig();
        var table = config.Tables.Single();
        var store = await NewStoreAsync();
        var identity = BindingFor(config, table).Identity;
        var sink = new W2Fix01P08GateTarget();
        var engine = new SyncEngineService([new FakeSourceAdapter()], sink, store);

        var healed = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);
        Assert.True(healed.Succeeded, healed.ErrorMessage);
        var probesBeforeDenied = sink.Probes;
        var putsBeforeDenied = sink.StreamLoads.Count;

        sink.FactsOverride = W2Fix01P08Facts.PermissionDenied;
        var denied = await engine.RunInspectionAsync(config, table, autoHealOverride: true, default);

        Assert.False(denied.Succeeded);
        Assert.Contains("target_permission_denied", denied.ErrorMessage);
        Assert.Empty(denied.Mismatches);
        Assert.Empty(denied.HealedPartitions);
        Assert.True(sink.Probes > probesBeforeDenied);
        Assert.Equal(putsBeforeDenied, sink.StreamLoads.Count);
        Assert.Empty(await store.GetPendingAsync(identity, default));
        Assert.Empty(await store.GetOpenBatchesAsync(identity, default));
    }
}
