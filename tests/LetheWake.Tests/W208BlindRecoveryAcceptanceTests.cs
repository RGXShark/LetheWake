using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

// W2-08 after-fix re-run of the SAME R1-R8 scenarios seeded by before-repro (same labels, same
// temporary partition names, same unknown receipts, same identities/digests). Compiled externally
// into LetheWake.Tests via CustomAfterMicrosoftCommonTargets; never part of the candidate tree.

internal static class W208BlindEvidence
{
    public static void Write(string name, object payload)
    {
        // W208 blind acceptance: no side files.
    }
}

public sealed class W208BlindRecoveryAcceptanceTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);
    private const string OtherMappingHash = "bw2-other-map-7d52";

    private static LetheWakeConfig BlindConfig(string dbPath)
    {
        var generated = CreateConfig(dbPath);
        var table = generated.Tables.Single() with
        {
            Name = "orders_blind_7d52",
            PipelineId = "orders_blind_7d52",
            SourceTable = "ORDERS_BLIND_7D52",
            TargetTable = "ods_orders_blind_7d52"
        };
        return generated with { ProjectName = "bw2_r_blind_7d52", Tables = [table] };
    }
    private sealed class Ctx
    {
        public required string DbPath { get; init; }
        public required SqliteStateStore Store { get; init; }
        public required PipelineIdentity Identity { get; init; }
        public required FakeDorisSink Sink { get; init; }
        public required FakeSourceAdapter Source { get; init; }
    }

    private static async Task<Ctx> FreshAsync(string name, Func<SqliteStateStore, PipelineIdentity, Task>? seed = null)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lw_w208a_r_{name}_{Guid.NewGuid():N}.db");
        var config = BlindConfig(dbPath);
        var table = config.Tables.Single();
        var identity = TablePlan.Create(config, table).Identity;
        var store = new SqliteStateStore(dbPath);
        await store.InitializeAsync(CancellationToken.None);
        if (seed is not null) await seed(store, identity);
        return new Ctx
        {
            DbPath = dbPath, Store = store, Identity = identity,
            Sink = new FakeDorisSink(), Source = new FakeSourceAdapter()
        };
    }

    private static TransferBatch Batch(string label, string? temp, string status = "UNKNOWN",
        BatchStage stage = BatchStage.Dispatched) =>
        new(label, "bw2-blind-r", SyncMode.Full, "s0", 0, "bw2-blind-digest", 2, temp, null, stage,
            new StreamLoadResult(label, status, null, null, 0, null)) { Binding = null };

    private static async Task<Dictionary<string, object?>> SnapshotAsync(Ctx ctx)
    {
        var open = await ctx.Store.GetOpenBatchesAsync(ctx.Identity, CancellationToken.None);
        var pending = await ctx.Store.GetPendingAsync(ctx.Identity, CancellationToken.None);
        var checkpoint = await ctx.Store.GetCheckpointAsync(ctx.Identity, CancellationToken.None);
        return new Dictionary<string, object?>
        {
            ["openBatches"] = open.Select(b => new Dictionary<string, object?>
            {
                ["label"] = b.Label, ["stage"] = b.Stage.ToString(),
                ["temporaryPartition"] = b.TemporaryPartition,
                ["receiptState"] = b.Receipt?.State.ToString(),
                ["receiptStatus"] = b.Receipt?.Status, ["binding"] = b.Binding
            }).ToArray(),
            ["pendingOperations"] = pending.Select(p => new Dictionary<string, object?>
            {
                ["id"] = p.Id, ["kind"] = p.Kind.ToString(), ["state"] = p.State.ToString(),
                ["name"] = p.Name, ["day"] = p.Day?.ToString("yyyy-MM-dd"),
                ["error"] = p.Error, ["binding"] = p.Binding
            }).ToArray(),
            ["checkpointExists"] = checkpoint is not null,
            ["sinkStreamLoadCount"] = ctx.Sink.StreamLoads.Count,
            ["sinkReplacedPartitions"] = ctx.Sink.ReplacedPartitions.Select(x => new Dictionary<string, object?>
            {
                ["day"] = x.Day.ToString("yyyy-MM-dd"), ["tempPartition"] = x.TempPartition
            }).ToArray(),
            ["sinkRefreshedMvs"] = ctx.Sink.RefreshedMvs.ToArray()
        };
    }

    private static async Task<Dictionary<string, object?>?> RunInspectionAsync(Ctx ctx, string scenario, bool autoHeal)
    {
        var config = BlindConfig(ctx.DbPath);
        var table = config.Tables.Single();
        var engine = new SyncEngineService([new FakeSourceAdapter()], ctx.Sink, ctx.Store);
        var report = await engine.RunInspectionAsync(config, table, autoHeal, CancellationToken.None);
        var snap = await SnapshotAsync(ctx);
        W208BlindEvidence.Write($"{scenario}.json", new Dictionary<string, object?>
        {
            ["scenario"] = scenario,
            ["entry"] = autoHeal ? "SyncEngineService.RunInspectionAsync(autoHealOverride: true)" : "SyncEngineService.RunInspectionAsync(autoHealOverride: false)",
            ["report"] = new Dictionary<string, object?>
            {
                ["succeeded"] = report.Succeeded, ["errorMessage"] = report.ErrorMessage,
                ["mismatchCount"] = report.Mismatches.Count,
                ["mismatchDays"] = report.Mismatches.Select(m => m.PartitionDay.ToString("yyyy-MM-dd")).ToArray(),
                ["healedPartitions"] = report.HealedPartitions.Select(d => d.ToString("yyyy-MM-dd")).ToArray(),
                ["verifiedPartitions"] = (report.VerifiedPartitions ?? []).Select(d => d.ToString("yyyy-MM-dd")).ToArray(),
                ["skipped"] = report.Skipped
            },
            ["stateAfter"] = snap
        });
        return new Dictionary<string, object?>
        {
            ["succeeded"] = report.Succeeded, ["errorMessage"] = report.ErrorMessage,
            ["mismatchCount"] = report.Mismatches.Count, ["healedCount"] = report.HealedPartitions.Count,
            ["skipped"] = report.Skipped, ["stateAfter"] = snap
        };
    }

    private static async Task<Dictionary<string, object?>> RunRebuildAsync(Ctx ctx, string scenario)
    {
        var config = BlindConfig(ctx.DbPath);
        var table = config.Tables.Single();
        var engine = new SyncEngineService([new FakeSourceAdapter()], ctx.Sink, ctx.Store);
        var report = await engine.RebuildPartitionAsync(config, table, Today, CancellationToken.None);
        var snap = await SnapshotAsync(ctx);
        W208BlindEvidence.Write($"{scenario}.json", new Dictionary<string, object?>
        {
            ["scenario"] = scenario,
            ["entry"] = "SyncEngineService.RebuildPartitionAsync(today)",
            ["report"] = new Dictionary<string, object?>
            {
                ["succeeded"] = report.Succeeded, ["errorMessage"] = report.ErrorMessage,
                ["rowsRead"] = report.RowsRead, ["rowsLoaded"] = report.RowsLoaded,
                ["batchesSent"] = report.BatchesSent
            },
            ["stateAfter"] = snap
        });
        return new Dictionary<string, object?>
        {
            ["succeeded"] = report.Succeeded, ["errorMessage"] = report.ErrorMessage,
            ["rowsLoaded"] = report.RowsLoaded, ["stateAfter"] = snap
        };
    }

    private static void AssertNoTargetSideEffects(Dictionary<string, object?> result, string expectedCode)
    {
        Assert.False((bool)result["succeeded"]!);
        Assert.Contains(expectedCode, result["errorMessage"]?.ToString());
        var snap = (Dictionary<string, object?>)result["stateAfter"]!;
        Assert.Equal(0, (int)snap["sinkStreamLoadCount"]!);
        Assert.Empty((Array)snap["sinkReplacedPartitions"]!);
        Assert.Empty((Array)snap["sinkRefreshedMvs"]!);
        Assert.False((bool)snap["checkpointExists"]!);
    }

    // ---------- same-identity formal-table Dispatched/UNKNOWN label ----------

    [Fact]
    public async Task AfterR1_FormalDispatched_ReadOnlyInspectionStillReports_NoWrites()
    {
        var ctx = await FreshAsync("formal_ro", (store, identity) =>
            store.RecordBatchAsync(identity, Batch("lw_blind_7d52_formal_ro", null), CancellationToken.None));
        try
        {
            var result = await RunInspectionAsync(ctx, "R1-formal-dispatched-readonly-after", autoHeal: false);
            Assert.True((bool)result["succeeded"]!);
            Assert.Equal(1, (int)result["mismatchCount"]!);
            Assert.Equal(0, (int)result["healedCount"]!);
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            Assert.Equal(0, (int)snap["sinkStreamLoadCount"]!);
            Assert.Empty((Array)snap["sinkReplacedPartitions"]!);
            Assert.Empty((Array)snap["sinkRefreshedMvs"]!);
            Assert.Single((Array)snap["openBatches"]!);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR2_FormalDispatched_AutoHealBlocked_PreservesLegacyAlias_NoWrites()
    {
        var ctx = await FreshAsync("formal_auto", (store, identity) =>
            store.RecordBatchAsync(identity, Batch("lw_blind_7d52_formal_auto", null), CancellationToken.None));
        try
        {
            var result = await RunInspectionAsync(ctx, "R2-formal-dispatched-autoheal-after", autoHeal: true);
            AssertNoTargetSideEffects(result, "recovery_unresolved_batches");
            Assert.Contains("resume_sync_before_repair", result["errorMessage"]?.ToString());
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            Assert.Single((Array)snap["openBatches"]!);
            Assert.Empty((Array)snap["pendingOperations"]!);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR3_FormalDispatched_RebuildBlocked_PreservesLegacyAlias_NoWrites()
    {
        var ctx = await FreshAsync("formal_rebuild", (store, identity) =>
            store.RecordBatchAsync(identity, Batch("lw_blind_7d52_formal_rebuild", null), CancellationToken.None));
        try
        {
            var result = await RunRebuildAsync(ctx, "R3-formal-dispatched-rebuild-after");
            AssertNoTargetSideEffects(result, "recovery_unresolved_batches");
            Assert.Contains("resume_sync_before_repair", result["errorMessage"]?.ToString());
            Assert.Equal(0L, result["rowsLoaded"]);
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            Assert.Single((Array)snap["openBatches"]!);
            Assert.Empty((Array)snap["pendingOperations"]!);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    // ---------- same-identity staged temporary-partition Dispatched/UNKNOWN label ----------

    [Fact]
    public async Task AfterR4_TempDispatched_ReadOnlyInspectionReports_NoWrites()
    {
        var ctx = await FreshAsync("temp_ro", (store, identity) =>
            store.RecordBatchAsync(identity, Batch("lw_blind_7d52_temp_ro", "tp_blind_7d52_ro"), CancellationToken.None));
        try
        {
            var result = await RunInspectionAsync(ctx, "R4-temp-dispatched-readonly-after", autoHeal: false);
            Assert.True((bool)result["succeeded"]!);
            Assert.Equal(1, (int)result["mismatchCount"]!);
            Assert.Equal(0, (int)result["healedCount"]!);
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            Assert.Equal(0, (int)snap["sinkStreamLoadCount"]!);
            Assert.Empty((Array)snap["sinkReplacedPartitions"]!);
            Assert.Empty((Array)snap["sinkRefreshedMvs"]!);
            Assert.Single((Array)snap["openBatches"]!);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR5_TempDispatched_AutoHealBlocked_ZeroWriteReplaceRefresh_KeepsOpen()
    {
        var ctx = await FreshAsync("temp_auto", (store, identity) =>
            store.RecordBatchAsync(identity, Batch("lw_blind_7d52_temp_auto", "tp_blind_7d52_auto"), CancellationToken.None));
        try
        {
            var result = await RunInspectionAsync(ctx, "R5-temp-dispatched-autoheal-after", autoHeal: true);
            AssertNoTargetSideEffects(result, "recovery_unresolved_batches");
            Assert.Equal(0, (int)result["healedCount"]!);
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            var open = ((object[])snap["openBatches"]!).Cast<Dictionary<string, object?>>().ToArray();
            Assert.Single(open);
            Assert.Equal("lw_blind_7d52_temp_auto", open[0]["label"]);
            Assert.Equal("Dispatched", open[0]["stage"]);
            Assert.Equal("Pending", open[0]["receiptState"]);
            Assert.Empty((Array)snap["pendingOperations"]!);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR6_TempDispatched_RebuildBlocked_ZeroWriteReplaceRefresh_KeepsOpen()
    {
        var ctx = await FreshAsync("temp_rebuild", (store, identity) =>
            store.RecordBatchAsync(identity, Batch("lw_blind_7d52_temp_rebuild", "tp_blind_7d52_rebuild"), CancellationToken.None));
        try
        {
            var result = await RunRebuildAsync(ctx, "R6-temp-dispatched-rebuild-after");
            AssertNoTargetSideEffects(result, "recovery_unresolved_batches");
            Assert.Equal(0L, result["rowsLoaded"]);
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            var open = ((object[])snap["openBatches"]!).Cast<Dictionary<string, object?>>().ToArray();
            Assert.Single(open);
            Assert.Equal("lw_blind_7d52_temp_rebuild", open[0]["label"]);
            Assert.Equal("Dispatched", open[0]["stage"]);
            Assert.Empty((Array)snap["pendingOperations"]!);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR7_PendingRepairPlusTempDispatched_RecoverBlocked_KeepsPendingAndOpen()
    {
        const string temp = "tp_blind_7d52_pending";
        var ctx = await FreshAsync("pending_recover", async (store, identity) =>
        {
            await store.RecordBatchAsync(identity, Batch("lw_blind_7d52_pending", temp), CancellationToken.None);
            var op = new PendingOperation("bw2-op-7d52", OperationKind.Repair, temp, OperationState.Replacing,
                Day: Today, Expected: new PartitionFingerprint(Today, 100, 1000m),
                DefinitionHash: "refresh", SubmittedAt: DateTimeOffset.UtcNow) { Binding = null };
            await store.SaveOperationAsync(identity, op, CancellationToken.None);
        });
        try
        {
            var result = await RunRebuildAsync(ctx, "R7-pending-repair-plus-temp-dispatched-recover-after");
            AssertNoTargetSideEffects(result, "recovery_unresolved_batches");
            Assert.Equal(0L, result["rowsLoaded"]);
            var snap = (Dictionary<string, object?>)result["stateAfter"]!;
            var open = ((object[])snap["openBatches"]!).Cast<Dictionary<string, object?>>().ToArray();
            Assert.Single(open);
            Assert.Equal("lw_blind_7d52_pending", open[0]["label"]);
            Assert.Equal("Dispatched", open[0]["stage"]);
            var pending = ((object[])snap["pendingOperations"]!).Cast<Dictionary<string, object?>>().ToArray();
            Assert.Single(pending);
            Assert.Equal("bw2-op-7d52", pending[0]["id"]);
            Assert.Equal("Repair", pending[0]["kind"]);
            Assert.Equal("Replacing", pending[0]["state"]);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    // ---------- different mapping on the same target: read-only must report, dangerous actions stay blocked ----------

    private static Func<SqliteStateStore, PipelineIdentity, Task> OtherMappingSeed = (store, identity) =>
        store.RecordBatchAsync(identity with { MappingHash = OtherMappingHash },
            Batch("lw_blind_7d52_other_mapping", null), CancellationToken.None);

    [Fact]
    public async Task AfterR8a_OtherMappingDispatched_ReadOnlyReportsSucceeds_NoWrites()
    {
        var ctx = await FreshAsync("other_mapping_ro", OtherMappingSeed);
        try
        {
            var hasIncompat = await ctx.Store.HasIncompatibleWorkAsync(ctx.Identity, CancellationToken.None);
            var otherOpen = await ctx.Store.GetOpenBatchesAsync(ctx.Identity with { MappingHash = OtherMappingHash }, CancellationToken.None);
            var config = BlindConfig(ctx.DbPath);
            var table = config.Tables.Single();
            var engine = new SyncEngineService([new FakeSourceAdapter()], ctx.Sink, ctx.Store);
            var report = await engine.RunInspectionAsync(config, table, false, CancellationToken.None);
            var snap = await SnapshotAsync(ctx);
            W208BlindEvidence.Write("R8a-other-mapping-readonly-after.json", new Dictionary<string, object?>
            {
                ["scenario"] = "R8a other-mapping Dispatched on same target, read-only after fix",
                ["entry"] = "RunInspectionAsync(autoHealOverride: false)",
                ["hasIncompatibleWorkBefore"] = hasIncompat,
                ["otherMappingOpenBefore"] = otherOpen.Count,
                ["report"] = new Dictionary<string, object?>
                {
                    ["succeeded"] = report.Succeeded, ["errorMessage"] = report.ErrorMessage,
                    ["mismatchCount"] = report.Mismatches.Count, ["healedCount"] = report.HealedPartitions.Count,
                    ["skipped"] = report.Skipped
                },
                ["stateAfter"] = snap
            });
            Assert.True(hasIncompat);
            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(1, report.Mismatches.Count);
            Assert.Empty(report.HealedPartitions);
            Assert.Equal(0, ctx.Sink.StreamLoads.Count);
            Assert.Empty(ctx.Sink.ReplacedPartitions);
            Assert.Empty(ctx.Sink.RefreshedMvs);
            Assert.Single(await ctx.Store.GetOpenBatchesAsync(ctx.Identity with { MappingHash = OtherMappingHash }, CancellationToken.None));
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR8b_OtherMappingDispatched_AutoHealBlocked_MappingHasUnfinishedWork()
    {
        var ctx = await FreshAsync("other_mapping_auto", OtherMappingSeed);
        try
        {
            var result = await RunInspectionAsync(ctx, "R8b-other-mapping-autoheal-after", autoHeal: true);
            AssertNoTargetSideEffects(result, "mapping_has_unfinished_work");
            Assert.Equal(0, (int)result["healedCount"]!);
            var otherOpen = await ctx.Store.GetOpenBatchesAsync(ctx.Identity with { MappingHash = OtherMappingHash }, CancellationToken.None);
            Assert.Single(otherOpen);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }

    [Fact]
    public async Task AfterR8c_OtherMappingDispatched_RebuildBlocked_MappingHasUnfinishedWork()
    {
        var ctx = await FreshAsync("other_mapping_rebuild", OtherMappingSeed);
        try
        {
            var result = await RunRebuildAsync(ctx, "R8c-other-mapping-rebuild-after");
            AssertNoTargetSideEffects(result, "mapping_has_unfinished_work");
            Assert.Equal(0L, result["rowsLoaded"]);
            var otherOpen = await ctx.Store.GetOpenBatchesAsync(ctx.Identity with { MappingHash = OtherMappingHash }, CancellationToken.None);
            Assert.Single(otherOpen);
        }
        finally
        {
            TestDatabase.Release(ctx.DbPath);
            if (File.Exists(ctx.DbPath)) File.Delete(ctx.DbPath);
        }
    }
}
