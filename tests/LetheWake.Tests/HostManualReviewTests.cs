using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LetheWake.Tests;

public sealed class HostManualReviewTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("lethewake-review-").FullName;
    private LetheWakeConfig Config() => new()
    {
        StateDbPath = Path.Combine(_directory, "test.db"),
        Sources = new() { ["source"] = new SourceConnectionConfig { Kind = SourceKind.MySql } },
        Doris = new DorisSinkConfig { Database = "demo" },
        Tables = [new TableSyncConfig { Name = "orders", SourceName = "source", SourceTable = "orders", TargetTable = "ods_orders" }]
    };

    [Fact]
    public async Task ConfirmationIsBoundToExplicitApprovalOriginalMappingOperationKindAndTargetLock()
    {
        var cfg = Config();
        var table = cfg.Tables[0];
        var plan = TablePlan.Create(cfg, table);
        var store = new SqliteStateStore(cfg.StateDbPath);
        await store.InitializeAsync(default);
        var marker = new SyncWatermark(null, 7, DateTimeOffset.UtcNow);
        await store.InitializeCheckpointAsync(plan.Identity, marker, false, default);
        var script = new PendingOperation("script", OperationKind.Script, "view", OperationState.Manual);
        await store.SaveOperationAsync(plan.Identity, script, default);
        await store.SaveOperationAsync(plan.Identity, script with { Id = "ack", Kind = OperationKind.Acknowledge }, default);
        await store.SaveOperationAsync(plan.Identity, script with { Id = "waiting", State = OperationState.Waiting }, default);

        Task Confirm(string id = "script", string? hash = null, bool applied = true, TableSyncConfig? candidate = null) =>
            ManualScriptReview.ConfirmAppliedAsync(store, cfg, candidate ?? table, id, hash ?? plan.MappingHash, applied, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm(applied: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm(hash: "old"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm(candidate: table with { TargetTable = "archive" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm("ack"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm("waiting"));
        await using (var lease = await store.TryAcquireTableLockAsync("target", plan.TargetKey, default))
        {
            Assert.NotNull(lease);
            var busy = await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm());
            Assert.Equal("target_busy", busy.Message);
        }

        Assert.Equal(3, (await store.GetPendingAsync(plan.Identity, default)).Count);
        await Confirm();
        var remaining = await store.GetPendingAsync(plan.Identity, default);
        Assert.Equal(["ack", "waiting"], remaining.Select(p => p.Id).Order().ToArray());
        Assert.Equal(marker, await store.GetCheckpointAsync(plan.Identity, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Confirm());
    }

    [Fact]
    public async Task InspectionHistoryRetainsSkipColdAndVerificationFlags()
    {
        var cfg = Config();
        var store = new SqliteStateStore(cfg.StateDbPath);
        await store.InitializeAsync(default);
        var day = new DateOnly(2026, 12, 10);
        var report = new InspectionReport("orders", day, day, DateTimeOffset.UtcNow, [], [], true, Skipped: true);
        await store.SaveInspectionReportAsync(report, default);
        await store.SaveInspectionReportAsync(report with
        {
            Skipped = false,
            IsCold = true,
            HealedPartitions = [day],
            VerifiedPartitions = [day]
        }, default);

        var history = await store.GetRecentInspectionReportsAsync("orders", 3, default);
        Assert.Equal(2, history.Count);
        Assert.True(history[0].IsCold);
        Assert.False(history[0].Skipped);
        Assert.Equal(day, Assert.Single(history[0].VerifiedPartitions!));
        Assert.True(history[1].Skipped);
        Assert.Null(history[1].VerifiedPartitions);
    }

    public void Dispose()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Config().StateDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        };
        using var connection = new SqliteConnection(connectionString.ToString());
        SqliteConnection.ClearPool(connection);
        Directory.Delete(_directory, recursive: true);
    }
}
