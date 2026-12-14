using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Exercise the actual read endpoints with a private SQLite database and no business connections.</summary>
public sealed class InspectionStatusTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-inspection-status-");
    private readonly DateOnly _day = new(2026, 5, 1);
    private readonly DateTimeOffset _checked = new(2026, 5, 15, 13, 0, 0, TimeSpan.FromHours(8));
    private readonly LetheWakeConfig _config;
    private readonly SqliteStateStore _store;
    private readonly PipelineIdentity _identity;

    public InspectionStatusTests()
    {
        _config = SyncEngineServiceTests.CreateConfig(Path.Combine(_directory.FullName, "state.db"));
        _store = new SqliteStateStore(_config.StateDbPath);
        _identity = TablePlan.Create(_config, _config.Tables.Single()).Identity;
    }

    private InspectionReport Report(int from, int to, params int[] mismatches) =>
        new(_identity.TableName, _day.AddDays(from), _day.AddDays(to), _checked,
            mismatches.Select(d => new PartitionDiff(_day.AddDays(d), 11, 10, 25m, 24m, "count")).ToArray(),
            [], true);

    private async Task VerifyAsync(int day, PipelineIdentity? identity = null, int minutes = 1)
    {
        var id = identity ?? _identity;
        var at = _checked.AddMinutes(minutes);
        var op = new PendingOperation(Guid.NewGuid().ToString("N"), OperationKind.Repair, "temporary",
            OperationState.Replacing, Day: _day.AddDays(day));
        await _store.SaveOperationAsync(id, op, default);
        var report = new SyncRunReport(id.TableName, SyncMode.PartitionRebuild, at.AddSeconds(-1), at, 11, 11, 1, 55, true);
        await _store.CommitAsync(id, new RunCommit(report, null, [], op.Id, op.Name), default);
    }

    private async Task BrowseAsync(LetheWakeConfig config, Func<HttpClient, Task> check, IStateStore? store = null)
    {
        var source = new SyncEngineServiceTests.FakeSourceAdapter();
        var target = new SyncEngineServiceTests.FakeDorisSink();
        var engine = new SyncEngineService([source], target, _store);
        await using var app = LetheWakeWebApp.Create(
            ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
            config, engine, store ?? _store, ["Oracle"], [source], target);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.Add("X-LetheWake-Format", "2");
            await check(client);
            Assert.Equal(0, source.DescribeCount);
            Assert.Empty(target.StreamLoads);
            Assert.Empty(target.ReplacedPartitions);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task<InspectionReport[]> HistoryAsync(HttpClient http, string query = "") =>
        (await http.GetFromJsonAsync<InspectionReport[]>("/api/history/inspect" + query))!;

    [Fact]
    public async Task OnlyALaterProofForTheExactMappingAndDayAppearsWithoutRewritingHistory()
    {
        await _store.InitializeAsync(default);
        var original = Report(0, 8, 0, 1, 2, 3, 4, 5, 6, 7) with
        {
            HealedPartitions = [_day], VerifiedPartitions = [_day]
        };
        await _store.SaveInspectionReportAsync(original, default);
        await VerifyAsync(0);
        await VerifyAsync(1);
        await VerifyAsync(2, minutes: 0);
        await VerifyAsync(3, minutes: -1);
        await VerifyAsync(4, _identity with { MappingHash = "old" });
        await VerifyAsync(5, _identity with { TargetKey = "unrelated" });
        await VerifyAsync(6, _identity with { PipelineId = "unrelated" });
        await VerifyAsync(7, _identity with { ProjectName = "unrelated" });
        await VerifyAsync(8);
        await BrowseAsync(_config, async http =>
        {
            var projected = Assert.Single(await HistoryAsync(http, "?onlyMismatch=true"));
            Assert.Equal(new[] { _day, _day.AddDays(1) }, projected.HealedPartitions);
            Assert.Equal(projected.HealedPartitions, projected.VerifiedPartitions);
            Assert.Equal(original.Mismatches, projected.Mismatches);
            var overview = await http.GetFromJsonAsync<JsonObject>("/api/overview");
            Assert.Equal(2, overview!["recentHealedPartitions"]!.GetValue<int>());
            Assert.Equal(8, overview["recentMismatches"]!.GetValue<int>());
            var replay = Assert.Single(await HistoryAsync(http, "?table=" + _identity.TableName));
            Assert.Equal(projected.VerifiedPartitions, replay.VerifiedPartitions);
        });
        var stored = Assert.Single(await _store.GetRecentInspectionReportsAsync(null, 50, default));
        Assert.Equal(original.Mismatches, stored.Mismatches);
        Assert.Equal(original.CheckedAtUtc, stored.CheckedAtUtc);
        Assert.Equal(original.VerifiedPartitions, stored.VerifiedPartitions);
        Assert.Equal(original.HealedPartitions, stored.HealedPartitions);
    }

    [Fact]
    public async Task LaterInspectionNeverInheritsOrErasesAnEarlierVerifiedRepair()
    {
        await _store.InitializeAsync(default);
        await _store.SaveInspectionReportAsync(Report(0, 0, 0), default);
        await VerifyAsync(0);
        await _store.SaveInspectionReportAsync(Report(0, 0) with { CheckedAtUtc = _checked.AddMinutes(2) }, default);
        await _store.SaveInspectionReportAsync(Report(0, 0, 0) with { CheckedAtUtc = _checked.AddMinutes(3) }, default);
        await BrowseAsync(_config, async http =>
        {
            var rows = await HistoryAsync(http);
            Assert.Equal(3, rows.Length);
            Assert.Empty(rows[0].HealedPartitions);
            Assert.Empty(rows[1].HealedPartitions);
            Assert.Equal(_day, Assert.Single(rows[2].VerifiedPartitions!));
            var overview = await http.GetFromJsonAsync<JsonObject>("/api/overview");
            Assert.Equal(1, overview!["recentHealedPartitions"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task MostRecentSuccessfulCoverageIsChosenPerDayAcrossHotAndColdWindows()
    {
        await _store.InitializeAsync(default);
        var latest = Report(0, 1, 1) with { TableName = _identity.TableName.ToUpperInvariant(), CheckedAtUtc = _checked.AddSeconds(10) };
        var previous = Report(0, 1, 0, 1);
        var cold = Report(-7, -5, -6) with { IsCold = true };
        var failed = Report(2, 2, 2) with { Succeeded = false, ErrorMessage = "inspection_failed" };
        var skipped = Report(3, 3, 3) with { Skipped = true };
        // Save out of time order. Current coverage depends on the report time, not its row ID.
        foreach (var row in new[] { latest, previous, cold, failed, skipped })
        {
            await _store.SaveInspectionReportAsync(row, default);
        }
        foreach (var d in new[] { -6, 0, 1, 2, 3 }) await VerifyAsync(d);

        await BrowseAsync(_config, async http =>
        {
            var rows = await HistoryAsync(http);
            Assert.Equal(5, rows.Length);
            Assert.True(rows[0].Skipped);
            Assert.Empty(rows[0].HealedPartitions);
            Assert.False(rows[1].Succeeded);
            Assert.Empty(rows[1].HealedPartitions);
            Assert.True(rows[2].IsCold);
            Assert.Equal(_day.AddDays(-6), Assert.Single(rows[2].VerifiedPartitions!));
            Assert.Empty(rows[3].HealedPartitions);
            Assert.Equal(_day.AddDays(1), Assert.Single(rows[4].VerifiedPartitions!));
        });
    }

    [Fact]
    public async Task AProofCannotRepairAnOutOfWindowDifferenceOrADifferentUnresolvedTable()
    {
        await _store.InitializeAsync(default);
        var table = _config.Tables.Single();
        var invalid = table with { Name = "missing", PipelineId = "missing", TargetName = "removed" };
        var config = _config with { Tables = [table, invalid] };
        await _store.SaveInspectionReportAsync(Report(0, 0, 1), default);
        await _store.SaveInspectionReportAsync(Report(1, 1, 1) with { TableName = "missing" }, default);
        await _store.SaveInspectionReportAsync(Report(1, 1, 1) with { TableName = "removed" }, default);
        await VerifyAsync(1);
        await BrowseAsync(config, async http =>
        {
            var rows = await HistoryAsync(http);
            Assert.Equal(3, rows.Length);
            Assert.All(rows, r => Assert.Empty(r.HealedPartitions));
            var overview = await http.GetFromJsonAsync<JsonObject>("/api/overview");
            Assert.Equal(0, overview!["recentHealedPartitions"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task MixedV2HistoryUsesCurrentPlanAndDoesNotRequireAnUninstalledPlugin()
    {
        await _store.InitializeAsync(default);
        var config = ConfigDocument.Parse("""
            {
              "FormatVersion":2, "ProjectName":"mixed", "StateDbPath":"state.db",
              "Connections":{
                "source":{"Role":"source","ProviderId":"lethewake.oracle","InstanceId":"local","Options":{}},
                "other":{"Role":"source","ProviderId":"missing.external","InstanceId":"external","Options":{}},
                "target":{"Role":"sink","ProviderId":"lethewake.doris","InstanceId":"test","Options":{"Database":"offline"}}
              },
              "Pipelines":[
                {"PipelineId":"active-id","Name":"orders","Source":"source","SourceTable":"ORDERS","Target":"target",
                 "TargetTable":"ods_orders","Strategy":"UpdateTime","UpdateTimeColumn":"MODIFIED","PartitionColumn":"DAY"},
                {"PipelineId":"missing-id","Name":"other","Source":"other","SourceTable":"other","Target":"target",
                 "TargetTable":"ods_other","Strategy":"full","PartitionColumn":"DAY"}
              ]
            }
            """, Path.Combine(_directory.FullName, "config.json"));
        var local = config.Tables[0];
        var missing = config.Tables[1];
        await _store.SaveInspectionReportAsync(Report(0, 0, 0) with { TableName = local.Name }, default);
        await _store.SaveInspectionReportAsync(Report(0, 0, 0) with { TableName = missing.Name }, default);
        await VerifyAsync(0, TablePlan.Create(config, local).Identity);
        await VerifyAsync(0, TablePlan.Create(config, missing with { SourceTable = "before" }).Identity);

        await BrowseAsync(config, async http =>
        {
            var rows = await HistoryAsync(http);
            Assert.Equal(_day, Assert.Single(rows.Single(r => r.TableName == local.Name).VerifiedPartitions!));
            Assert.Empty(rows.Single(r => r.TableName == missing.Name).HealedPartitions);
            var overview = await http.GetFromJsonAsync<JsonObject>("/api/overview");
            Assert.Equal(1, overview!["recentHealedPartitions"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task LegacyReadOnlyHistoryRetainsUnverifiedRepairsWithoutAnEvidenceProvider()
    {
        var original = Report(0, 1, 0, 1) with { HealedPartitions = [_day] };
        await BrowseAsync(_config, async http =>
        {
            var row = Assert.Single(await HistoryAsync(http));
            Assert.Equal(original.Mismatches, row.Mismatches);
            Assert.Equal(_day, Assert.Single(row.HealedPartitions));
            Assert.Empty(row.VerifiedPartitions ?? []);
        }, new HistoryOnlyStore(original));
    }

    private sealed class HistoryOnlyStore(InspectionReport report) : IStateStore
    {
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<InspectionReport>> GetRecentInspectionReportsAsync(string? tableName, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<InspectionReport>>([report]);

        // Every other call, including any attempted history rewrite, fails the request.
        public ValueTask<IAsyncDisposable?> TryAcquireTableLockAsync(string projectName, string tableName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SyncWatermark?> GetWatermarkAsync(string projectName, string tableName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<StoredWatermarkEntry>> GetAllWatermarksAsync(string projectName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SaveWatermarkAsync(string projectName, string tableName, SyncWatermark watermark, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SaveSyncReportAsync(SyncRunReport report, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveInspectionReportAsync(InspectionReport report, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SyncRunReport>> GetRecentSyncReportsAsync(string? tableName, int limit, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SaveWideTableReportAsync(WideTableRunReport report, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<WideTableRunReport>> GetRecentWideTableReportsAsync(string? wideTableName, int limit, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    public void Dispose()
    {
        TestDatabase.Release(_config.StateDbPath);
        _directory.Delete(recursive: true);
    }
}
