using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LetheWake.Tests;

public sealed class VerifiedRepairTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-verified-repair-");
    private readonly PipelineIdentity _identity = new("project", "pipeline", "mapping", "target", "orders");
    private readonly DateOnly _day = new(2026, 4, 10);
    private readonly DateTimeOffset _at = new(2026, 4, 18, 10, 0, 0, TimeSpan.FromHours(8));
    private string FileName => Path.Combine(_directory.FullName, "state.db");
    private SqliteStateStore Store => new(FileName);

    private static PendingOperation Repair(DateOnly day) =>
        new(Guid.NewGuid().ToString("N"), OperationKind.Repair, "temporary_19700101", OperationState.Replacing,
            Day: day, Expected: new PartitionFingerprint(day, 1, 2m));

    private static RunCommit Commit(PendingOperation op, DateTimeOffset at, bool succeeded = true) =>
        new(new SyncRunReport("orders", SyncMode.PartitionRebuild, at.AddMinutes(-1), at,
            1, 1, 1, 8, succeeded), null, [], op.Id, op.Name);

    private async Task VerifyAsync(PipelineIdentity identity, DateOnly day, DateTimeOffset at)
    {
        var op = Repair(day);
        await Store.SaveOperationAsync(identity, op, default);
        await Store.CommitAsync(identity, Commit(op, at), default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualRebuildRequiresTheFinalFormalPartitionCheck(bool matches)
    {
        var config = SyncEngineServiceTests.CreateConfig(FileName);
        var table = config.Tables.Single();
        var identity = TablePlan.Create(config, table).Identity;
        var sink = matches ? new SyncEngineServiceTests.FakeDorisSink() : new MismatchedSink();
        var engine = new SyncEngineService([new SyncEngineServiceTests.FakeSourceAdapter()], sink, Store);
        var result = await engine.RebuildPartitionAsync(config, table, _day, default);

        if (matches) Assert.True(result.Succeeded, result.ErrorMessage);
        else Assert.False(result.Succeeded);
        Assert.Single(sink.ReplacedPartitions);
        Assert.Empty(await Store.GetRecentInspectionReportsAsync(table.Name, 5, default));
        var proofs = await Store.GetVerifiedRepairsAsync(config.ProjectName, default);
        if (matches)
        {
            var proof = Assert.Single(proofs);
            Assert.Equal(new VerifiedRepair(identity.PipelineId, identity.MappingHash, identity.TargetKey, _day,
                result.FinishedAtUtc), proof);
        }
        else
        {
            Assert.Empty(proofs);
            Assert.Equal(OperationKind.Repair, Assert.Single(await Store.GetPendingAsync(identity, default)).Kind);
        }
    }

    private sealed class MismatchedSink : SyncEngineServiceTests.FakeDorisSink
    {
        public override Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            DorisSinkConfig sink, TableSyncConfig table, DateOnly fromDay, DateOnly toDay, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartitionFingerprint>>([new(toDay, 99, 990m)]);
    }

    [Fact]
    public async Task SuccessfulRecoverySurvivesReopenWithoutChangingInspectionOrInferringTheDate()
    {
        await Store.InitializeAsync(default);
        var diff = new PartitionDiff(_day, 1, 3, 2m, 9m, "rows");
        var original = new InspectionReport("orders", _day, _day, _at.AddHours(-1), [diff], [], true);
        await Store.SaveInspectionReportAsync(original, default);
        var op = Repair(_day) with { Error = "lost_reply" };
        await Store.SaveOperationAsync(_identity, op, default);
        Assert.Empty(await Store.GetVerifiedRepairsAsync("project", default));
        await Store.CommitAsync(_identity, Commit(op, _at), default);

        var reopened = Store;
        await reopened.InitializeAsync(default);
        IVerifiedRepairStore reader = reopened;
        var proof = Assert.Single(await reader.GetVerifiedRepairsAsync("project", default));
        Assert.Equal(new VerifiedRepair("pipeline", "mapping", "target", _day, _at.ToUniversalTime()), proof);
        Assert.Equal(TimeSpan.Zero, proof.VerifiedAtUtc.Offset);
        Assert.Empty(await reopened.GetPendingAsync(_identity, default));
        var inspection = Assert.Single(await reopened.GetRecentInspectionReportsAsync("orders", 2, default));
        Assert.Equal(original.CheckedAtUtc, inspection.CheckedAtUtc);
        Assert.Equal(diff, Assert.Single(inspection.Mismatches));
        Assert.Empty(inspection.HealedPartitions);
        Assert.Empty(inspection.VerifiedPartitions ?? []);
        // A duplicate completion cannot promote an already closed operation to a newer time.
        await reopened.CommitAsync(_identity, Commit(op, _at.AddHours(1)), default);
        Assert.Equal(proof, Assert.Single(await reader.GetVerifiedRepairsAsync("project", default)));
    }

    [Fact]
    public async Task UpsertIsMonotonicAndTheReadWindowUsesVerificationTimeAndExactIdentity()
    {
        await Store.InitializeAsync(default);
        await VerifyAsync(_identity, _day, _at.AddMinutes(-5));
        await VerifyAsync(_identity with { TableName = "renamed" }, _day, _at);
        await VerifyAsync(_identity, _day, _at.AddMinutes(-2));
        await VerifyAsync(_identity, _day.AddDays(-1), _at.AddMinutes(-1));
        await VerifyAsync(_identity with { ProjectName = "other" }, _day, _at.AddMinutes(1));
        await VerifyAsync(_identity with { MappingHash = "next" }, _day, _at.AddMinutes(2));
        await VerifyAsync(_identity with { PipelineId = "other" }, _day, _at.AddMinutes(3));
        await VerifyAsync(_identity with { TargetKey = "other" }, _day, _at.AddMinutes(4));

        Assert.Equal(5, (await Store.GetVerifiedRepairsAsync("project", default)).Count);
        Assert.Single(await Store.GetVerifiedRepairsAsync("other", default));
        var window = await Store.GetVerifiedRepairsAsync("project", _at, default);
        Assert.Equal(4, window.Count);
        Assert.Equal("other", window[0].TargetKey);
        Assert.Equal("other", window[1].PipelineId);
        Assert.Equal("next", window[2].MappingHash);
        Assert.Equal(_at, window[3].VerifiedAtUtc);
        Assert.Empty(await Store.GetVerifiedRepairsAsync("project", _at.AddMinutes(5), default));
    }

    [Fact]
    public async Task AReportAloneOrAnUnconfirmedOperationNeverProducesVerification()
    {
        await Store.InitializeAsync(default);
        var sample = Repair(_day);
        await Store.CommitAsync(_identity, Commit(sample, _at) with { FinishedRepair = null }, default);
        var operations = new[]
        {
            Repair(_day) with { Kind = OperationKind.Cleanup },
            Repair(_day) with { State = OperationState.Manual },
            Repair(_day) with { Day = null },
            Repair(_day) with { Day = _day.AddDays(1) }
        };
        foreach (var op in operations)
        {
            await Store.SaveOperationAsync(_identity, op, default);
            await Store.CommitAsync(_identity, Commit(op, _at), default);
        }
        await Store.SaveOperationAsync(_identity, sample, default);
        await Store.CommitAsync(_identity, Commit(sample, _at, false), default);
        Assert.Empty(await Store.GetVerifiedRepairsAsync("project", default));
    }

    [Fact]
    public async Task AnAbortedCommitLeavesTheRepairPendingAndTheProjectionUnchanged()
    {
        await Store.InitializeAsync(default);
        var op = Repair(_day);
        await Store.SaveOperationAsync(_identity, op, default);
        var refresh = new PendingOperation("conflict", OperationKind.Refresh, "view");
        await Store.SaveOperationAsync(_identity with { PipelineId = "other" }, refresh, default);
        var commit = Commit(op, _at);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store.CommitAsync(_identity, commit with { Operations = [refresh] }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store.CommitAsync(_identity with { TargetKey = "different" }, commit, default));
        Assert.Empty(await Store.GetVerifiedRepairsAsync("project", default));
        Assert.Equal(op, Assert.Single(await Store.GetPendingAsync(_identity, default)));
        Assert.Empty(await Store.GetRecentSyncReportsAsync("orders", 10, default));
        await Store.CommitAsync(_identity, commit, default);
        Assert.Single(await Store.GetVerifiedRepairsAsync("project", default));
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FileName, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private
        }.ToString());
        SqliteConnection.ClearPool(connection);
        _directory.Delete(recursive: true);
    }
}
