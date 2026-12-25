using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for P1-1 (02 fix): real temporary SQLite persists a
/// bounded scan cursor across coordinator instances AND across a SQLite reopen. We observe the
/// labels actually queried per round and prove each label is queried in a different round, then
/// the final round adjudicates without a budget error.
/// </summary>
public sealed class W1Fix08RecoveryScanRestartTests : IDisposable
{
    private const string Digest = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
    private static readonly string[] s_labels = ["w1fix08_scan_a", "w1fix08_scan_b", "w1fix08_scan_c"];

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix08-scan-");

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

    private static TransferBatch Batch(string label, int ordinal) =>
        new(label, "w1fix08-run", SyncMode.Full, "split-w1fix08", ordinal, Digest, 10, null, null,
            BatchStage.Dispatched);

    private static RecoveryCoordinationRequest Request(ExecutionPlanBinding binding) => new()
    {
        Identity = binding.Identity,
        ExpectedTarget = binding.ExpectedTarget,
        Mode = SyncMode.Full,
        RunId = "w1fix08"
    };

    [Fact]
    public async Task W1Fix08_BoundedScan_MaxOne_ReopenSqlite_QueriesEachLabelInOrder_ThenCompletes()
    {
        var binding = ExecutionSnapshot.Create(CreateConfig(Db)).Bind(0);
        var seed = new SqliteStateStore(Db);
        await seed.InitializeAsync(default);
        for (var i = 0; i < s_labels.Length; i++)
        {
            await seed.RecordBatchAsync(binding.Identity, Batch(s_labels[i], i), default);
        }

        // Round 0 over the original SQLite file: only label a is queried, then the budget blocks.
        var recording0 = new W1Fix02RecordingStore(seed) { Round = 0 };
        var first = new RecoveryCoordinationService(recording0, binding, maxScanQueries: 1);
        var r0 = await first.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", r0.ReasonCode);
        Assert.Equal([s_labels[0]], recording0.Labels(0, "query"));
        Assert.Equal(1, recording0.Count(0, "query"));
        Assert.False(first.LastScanState!.Complete);
        Assert.Equal(1, first.LastScanState.NextIndex);

        // Simulate a process restart: release SQLite pooled handles, reopen the same file and use a
        // brand-new coordinator. No in-memory state from `first` is passed along.
        TestDatabase.Release(Db);
        var reopened1 = new SqliteStateStore(Db);
        var recording1 = new W1Fix02RecordingStore(reopened1) { Round = 1 };
        var second = new RecoveryCoordinationService(recording1, binding, maxScanQueries: 1);
        var r1 = await second.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", r1.ReasonCode);
        Assert.Equal([s_labels[1]], recording1.Labels(1, "query"));
        Assert.Equal(2, second.LastScanState!.NextIndex);

        // Second restart/reopen: the third call reaches the last label and adjudicates without a
        // budget error; the persisted scan state records all three labels in order.
        TestDatabase.Release(Db);
        var reopened2 = new SqliteStateStore(Db);
        var recording2 = new W1Fix02RecordingStore(reopened2) { Round = 2 };
        var third = new RecoveryCoordinationService(recording2, binding, maxScanQueries: 1);
        var r2 = await third.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", r2.ReasonCode);
        Assert.Equal([s_labels[2]], recording2.Labels(2, "query"));
        Assert.True(third.LastScanState!.Complete);
        Assert.Equal(3, third.LastScanState.NextIndex);
        Assert.Equal(3, third.LastScanState.QueriesUsed);
        Assert.Equal(s_labels, third.LastScanState.ScannedLabels);

        var persisted = await ((IRecoveryScanProgressStore)reopened2)
            .GetRecoveryScanProgressAsync(binding.Identity, default);
        Assert.NotNull(persisted);
        Assert.True(persisted!.Complete);
        Assert.Equal(3, persisted.NextIndex);
        Assert.Equal(s_labels, persisted.Snapshots.Select(snapshot => snapshot.Anchor.Label).ToArray());
    }

    [Fact]
    public async Task W1Fix08_ScanSetChangedAfterPartialProgress_RestartsFromFirstLabel()
    {
        var binding = ExecutionSnapshot.Create(CreateConfig(Db)).Bind(0);
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        for (var i = 0; i < s_labels.Length; i++)
        {
            await store.RecordBatchAsync(binding.Identity, Batch(s_labels[i], i), default);
        }

        var rec0 = new W1Fix02RecordingStore(store) { Round = 0 };
        var first = new RecoveryCoordinationService(rec0, binding, maxScanQueries: 1);
        await first.BeginRunAsync(Request(binding), default);
        Assert.Equal([s_labels[0]], rec0.Labels(0, "query"));

        // A new Dispatched batch is recorded mid-round: the old partially probed snapshot must not
        // be stitched with the new set. The next call restarts at label a.
        await store.RecordBatchAsync(binding.Identity, Batch("w1fix08_scan_d", 3), default);
        var rec1 = new W1Fix02RecordingStore(store) { Round = 1 };
        var second = new RecoveryCoordinationService(rec1, binding, maxScanQueries: 1);
        var r1 = await second.BeginRunAsync(Request(binding), default);

        Assert.Equal("recovery_scan_budget_exhausted", r1.ReasonCode);
        Assert.Equal([s_labels[0]], rec1.Labels(1, "query"));
        Assert.False(second.LastScanState!.Complete);
        Assert.Equal(1, second.LastScanState.NextIndex);
        Assert.Equal(4, second.LastScanState.BatchCount);
        Assert.Single(second.LastScanState.Snapshots);
    }
}