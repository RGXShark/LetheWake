using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix02 / 05: A1/A2 end-to-end through the official RunTableSyncAsync entry (trusted freeze →
/// schema verification → probe/full scan → pipeline → commit). Mirrors the independent review Edge
/// cases with the real engine + SqliteStateStore and asserts the whole call chain, not only the
/// binding helper: stale caller objects must be rejected before any probe/read/PUT and leave no
/// watermark, while the authoritative config / actual matching schema still succeeds.
/// </summary>
public sealed class W1Fix02A05BindingJunctionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix02a05-join-");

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
    public async Task A1_StaleTableCannotClearFrozenSchemaPin_ZeroPutNoWatermark()
    {
        var cfg = CreateConfig(Db);
        var before = cfg.Tables.Single();
        cfg = cfg with { Tables = [before with { ExpectedSchemaFingerprint = "v2:" + new string('a', 64) }] };
        var source = new FakeSourceAdapter();
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        // The old pre-pin table (null fingerprint) is passed as an ordinary caller argument.
        var report = await new SyncEngineService([source], sink, store)
            .RunTableSyncAsync(cfg, before, SyncMode.Full, default);

        Assert.False(report.Succeeded);
        Assert.Contains("execution_binding_stale_table", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ExpectedSchemaFingerprint", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("v2:aaaa", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(0, sink.StreamLoads.Count);
        Assert.Equal(0, source.DescribeCount);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, before.Name, default));
    }

    [Fact]
    public async Task A1_CurrentTableWithMismatchedPin_IsRejectedAsSchemaChanged_ZeroPut()
    {
        var cfg = CreateConfig(Db);
        var before = cfg.Tables.Single();
        var pinned = before with { ExpectedSchemaFingerprint = "v2:" + new string('a', 64) };
        cfg = cfg with { Tables = [pinned] };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        // False control: the caller table IS the current authoritative table, but the pinned
        // fingerprint does not match the simulated source schema ("fake-fp") — still no PUT.
        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(cfg, pinned, SyncMode.Full, default);

        Assert.False(report.Succeeded);
        Assert.Contains("source_schema_changed", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, before.Name, default));
    }

    [Fact]
    public async Task A1_MatchingActualSchemaPin_Succeeds()
    {
        var cfg = CreateConfig(Db);
        var table = cfg.Tables.Single() with { ExpectedSchemaFingerprint = "fake-fp" };
        cfg = cfg with { Tables = [table] };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.NotNull(await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default));
    }

    [Fact]
    public async Task A1_AuthoritySyncedLegalTuning_FourRuntimeParameters_Succeeds()
    {
        var cfg = CreateConfig(Db);
        var table = cfg.Tables.Single();
        var tuned = table with
        {
            BatchRowCount = 3,
            WriteParallelism = 1,
            Parallelism = 1,
            MaxBatchBytes = 1024 * 1024
        };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        // Only the 4 runtime tuning parameters differ from the frozen config: still allowed.
        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
            .RunTableSyncAsync(cfg, tuned, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.NotEmpty(sink.StreamLoads);
        Assert.NotNull(await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default));
    }

    [Fact]
    public async Task A2_StaleInitialSequence_CannotMoveFrozenStart_NoProbeNoPutNoWatermark()
    {
        var cfg = CreateConfig(Db);
        var frozen = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = 9000
        };
        cfg = cfg with { Tables = [frozen] };
        var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);
        var stale = frozen with { InitialSequence = 9009 };

        var report = await new SyncEngineService([source], sink, store)
            .RunTableSyncAsync(cfg, stale, SyncMode.Full, default);

        Assert.False(report.Succeeded);
        Assert.Contains("execution_binding_stale_table", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("InitialSequence", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("9009", report.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(0, source.ProbeCount);
        Assert.Equal(0, source.FullSplitReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, frozen.Name, default));
    }

    [Fact]
    public async Task A2_CurrentTable_CommitsFrozenStart9000()
    {
        var cfg = CreateConfig(Db);
        var frozen = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = 9000
        };
        cfg = cfg with { Tables = [frozen] };
        var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        var report = await new SyncEngineService([source], sink, store)
            .RunTableSyncAsync(cfg, frozen, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(9000, (await store.GetWatermarkAsync(cfg.ProjectName, frozen.Name, default))?.LastSequence);
        Assert.Equal(3, sink.StreamLoads.Count);
        Assert.Equal(2, source.ProbeCount);
    }

    [Fact]
    public async Task A2_AuthoritySyncedContentEqualCopy_Commits9000()
    {
        var cfg = CreateConfig(Db);
        var frozen = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = 9000
        };
        cfg = cfg with { Tables = [frozen] };
        var source = new W1Fix06ProbeSource { Facts = W1Fix06Facts.KnownSafeStart() };
        var sink = new FakeDorisSink();
        var store = new SqliteStateStore(Db);

        // A content-equal copy of the (already authoritative) table still matches the frozen config.
        var equalCopy = frozen with { BatchRowCount = frozen.BatchRowCount };
        var report = await new SyncEngineService([source], sink, store)
            .RunTableSyncAsync(cfg, equalCopy, SyncMode.Full, default);

        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(9000, (await store.GetWatermarkAsync(cfg.ProjectName, frozen.Name, default))?.LastSequence);
    }
}
