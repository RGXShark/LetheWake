using System.Runtime.CompilerServices;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Plugins;
using LetheWake.Core.Reconciliation;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class W8AuditTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("lw-audit-");
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public async Task BackgroundMergeYieldsWithoutChangingResultsAndDisposesBothCursors()
    {
        var closed = 0;
        var caller = Environment.CurrentManagedThreadId;
        IEnumerable<ComparisonRow<int, int>> Rows(int changed)
        {
            try
            {
                for (var i = 0; i < 20000; i++)
                    yield return new(i, i == changed ? 1 : 0);
            }
            finally { Interlocked.Increment(ref closed); }
        }
        var changes = new List<int>();
        int worker = 0;
        var result = await OrderedDiff.CompareBackgroundAsync(Rows(5), Rows(-1), Comparer<int>.Default,
            (a,b) => a == b, (_,key) => changes.Add(key), default, _ => worker = Environment.CurrentManagedThreadId);
        Assert.Equal(new ComparisonResult(20000,20000,0,0,1), result);
        Assert.Equal(5, Assert.Single(changes));
        Assert.NotEqual(caller,worker);
        Assert.Equal(2,closed);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OrderedDiff.CompareBackgroundAsync(
            Rows(-1),Rows(-1),Comparer<int>.Default,(a,b) => a == b, (_,_) => { },stop.Token,
            n => { if (n >= 4096) stop.Cancel(); }));
        Assert.Equal(4,closed);
    }

    [Fact]
    public void SpilledRowsRemainOrderedAndTemporaryFilesAreRemoved()
    {
        var budget = new ComparisonBudget(new VerificationPolicy { MemoryMiB = 4 });
        using (var index = new SortedRowIndex(budget,_dir.FullName,default))
        {
            for (var i = 4095; i >= 0; i--)
                index.Add(i.ToString("D6"), Encoding.UTF8.GetBytes("private-data-" + new string('x',512)));
            Assert.Equal(Enumerable.Range(0,4096).Select(i => i.ToString("D6")),index.Sorted().Select(r=>r.Key));
            Assert.True(budget.SpillBytes > 0);
            foreach (var f in _dir.GetFiles())
                Assert.DoesNotContain("private-data",Encoding.UTF8.GetString(File.ReadAllBytes(f.FullName)));
            using var file = File.OpenWrite(_dir.GetFiles()[0].FullName);
            file.SetLength(12);
            file.Close();
            Assert.ThrowsAny<Exception>(() => index.Sorted().ToList());
        }
        Assert.Empty(_dir.GetFiles());
    }

    [Fact]
    public void ExhaustionAndDuplicateKeysAreNotSuccess()
    {
        using var index = new SortedRowIndex(new ComparisonBudget(new VerificationPolicy
            { MemoryMiB = 4, TempMiB = 0 }),_dir.FullName,default);
        index.Add("a",new byte[700000]);
        Assert.Throws<InvalidOperationException>(()=>index.Add("b",new byte[700000]));
        using var duplicate = new SortedRowIndex(new ComparisonBudget(new VerificationPolicy()),_dir.FullName,default);
        duplicate.Add("a",[1]);
        duplicate.Add("a",[2]);
        Assert.Throws<InvalidOperationException>(()=>duplicate.Sorted().ToList());
    }

    [Fact]
    public void CompositeKeysPreserveWhitespaceAndBoundaries()
    {
        var key = SortedRowIndex.KeySelector(new TableSyncConfig { Columns=["X","Y"],PrimaryKeys=["X","Y"] });
        Assert.NotEqual(key(new RowRecord(["1","23"])),key(new RowRecord(["12","3"])));
        Assert.NotEqual(key(new RowRecord(["1","x"])),key(new RowRecord(["1 ","x"])));
        Assert.Throws<InvalidOperationException>(()=>key(new RowRecord(["x",null])));
    }

    [Fact]
    public void OvernightWindowUsesUtc()
    {
        var policy = new VerificationPolicy { WindowStartHourUtc = 22, WindowEndHourUtc = 3 };
        Assert.True(FullAudit.InWindow(policy, DateTimeOffset.UnixEpoch));
        Assert.False(FullAudit.InWindow(policy, DateTimeOffset.UnixEpoch.AddHours(3)));
    }

    [Fact]
    public void SharedOrUnfencedPlansCannotDelete()
    {
        var identity = new PipelineIdentity("proj","pipeline","mapping","target","table");
        var now = DateTimeOffset.UtcNow;
        var evidence = new AuditSummary("run","mapping",now,now,new ComparisonResult(4,5,0,1,0),
            "observed_difference",0,true);
        Assert.False(ControlledRepair.Preview(identity,evidence,new VerificationPolicy(),true,now).CanExecute);
        var exclusive = new VerificationPolicy { Ownership = TargetOwnership.Exclusive };
        Assert.False(ControlledRepair.Preview(identity,evidence,exclusive,true,now).CanExecute);
        var fenced = evidence with { State = "fenced_difference" };
        Assert.False(ControlledRepair.Preview(identity,fenced,exclusive,false,now).CanExecute);
        Assert.False(ControlledRepair.Preview(identity,fenced,exclusive,true,now.AddHours(1)).CanExecute);
        Assert.True(ControlledRepair.Preview(identity,fenced,exclusive,true,now).CanExecute);
    }

    private sealed class Fence : IFencedRepairProvider, IFencedRepairLease
    {
        public bool Valid = true;
        public int Writes;
        public Task<IFencedRepairLease?> AcquireAsync(RepairPreview preview, CancellationToken ct) =>
            Task.FromResult<IFencedRepairLease?>(this);
        public Task<bool> RevalidateAsync(RepairPreview preview, CancellationToken ct) => Task.FromResult(Valid);
        public Task<bool> ApplyOnceAsync(RepairPreview preview, CancellationToken ct)
        {
            if (Writes != 0) return Task.FromResult(false);
            Writes++;
            return Task.FromResult(true);
        }
        public Task<ComparisonResult> ReadBackAsync(CancellationToken ct) =>
            Task.FromResult(new ComparisonResult(4,4,0,0,0));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task RepairRequiresExactScopeLimitsAndAnExclusiveFence()
    {
        var path = Path.Combine(_dir.FullName, "repair.db");
        var store = new LetheWake.Storage.Sqlite.SqliteStateStore(path);
        try
        {
            await store.InitializeAsync(default);
            var identity = new PipelineIdentity("p","id","map","dst","table");
            var now = DateTimeOffset.UtcNow;
            var audit = new AuditSummary("a","map",now,now,new(4,5,0,1,0),"fenced_difference",0,true);
            var preview = ControlledRepair.Preview(identity,audit,new() { Ownership=TargetOwnership.Exclusive },true,now);
            var grant = new RepairGrant("operator",preview.PlanId,now.AddMinutes(1),1,0.2m,false);
            var fence = new Fence();
            Task<ComparisonResult> Run(RepairPreview plan, RepairGrant permission) =>
                ControlledRepair.ExecuteAsync(plan,permission,fence,store,TimeProvider.System,default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(preview with
                { Identity=identity with { ProjectName="elsewhere" } },grant));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(preview,grant with { MaxDeletes=0 }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(preview,grant with { MaxDeleteRatio=0.19m }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(preview,grant with { ExpiresAt=now }));
            fence.Valid = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(preview,grant));
            Assert.Equal(0,fence.Writes);
            fence.Valid = true;
            Assert.True((await Run(preview,grant)).Equal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(preview,grant));
            Assert.Equal(1,fence.Writes);
        }
        finally { TestDatabase.Release(path); }
    }

    private sealed class Target : FakeDorisSink, IVerificationReader
    {
        public int ExtraRows { get; set; }
        public bool FailRead { get; set; }
        public IAsyncEnumerable<RowRecord> ReadKeysAsync(DorisSinkConfig sink, TableSyncConfig table, IReadOnlyList<string[]> keys,
            CancellationToken ct) => throw new NotSupportedException();
        public async IAsyncEnumerable<RowRecord> ScanAsync(DorisSinkConfig sink, TableSyncConfig table,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var time = new DateTime(2026,12,10,12,0,0);
            yield return new RowRecord([4L,50m,time.Date,time]);
            yield return new RowRecord([6L,40m,time.Date,time]);
            for (var i = 0; i < ExtraRows; i++)
                yield return new RowRecord([100L + i, 40m, time.Date, time]);
            if (FailRead) throw new TimeoutException();
        }
    }

    [Fact]
    public async Task ResumeSealedSnapshotAfterCancellationWithoutReadingLiveRows()
    {
        var config = CreateConfig(Path.Combine(_dir.FullName, "resume.db"));
        var table = config.Tables.Single() with
        {
            Verification = new VerificationPolicy { MaxRowsPerSecond = 1000000, MemoryMiB = 16 }
        };
        config = config with { Tables = [table] };
        var target = new Target { ExtraRows = 80000 };
        using var registry = ConnectorRegistry.Create([new FakeSourceAdapter()], target);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var scan = Task.Run(() => new FullAudit(registry).RunAsync(config, table, cancel.Token));
        while (!scan.IsCompleted)
        {
            if (_dir.EnumerateFiles("Extra-1340.json", SearchOption.AllDirectories).Any())
            {
                cancel.Cancel();
                break;
            }
            await Task.Delay(5);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        target.FailRead = true;
        var result = await new FullAudit(registry).RunAsync(config, table, default);
        Assert.Equal(80001, result.Counts.Extra);
        Assert.Equal(1, result.Counts.Missing);
        Assert.Equal(1, result.Counts.Changed);
        Assert.Empty(_dir.GetFiles("cursor.bin", SearchOption.AllDirectories));
        Assert.Empty(_dir.GetFiles("image-*.bin", SearchOption.AllDirectories));
        Assert.Single(FullAudit.Page(config, table, 1601, "Extra").Items);
    }

    [Fact]
    public async Task CategoryPagesAndInterruptedScanRetainTheLastCompletedSnapshot()
    {
        var config = CreateConfig(Path.Combine(_dir.FullName, "pages.db"));
        var table = config.Tables.Single();
        var target = new Target { ExtraRows = 100 };
        using var registry = ConnectorRegistry.Create([new FakeSourceAdapter()], target);
        var audit = new FullAudit(registry);
        var first = await audit.RunAsync(config, table, default);
        var pages = Enumerable.Range(1, 3).SelectMany(page => FullAudit.Page(config, table, page).Items).ToList();
        Assert.Equal(103, pages.Count);
        Assert.Equal(103, pages.Select(x => x.KeyReference).Distinct().Count());
        Assert.Single(FullAudit.Page(config, table, 3, "Extra").Items);
        Assert.Equal("Changed", pages.Last().Kind);
        target.FailRead = true;
        await Assert.ThrowsAsync<TimeoutException>(() => audit.RunAsync(config, table, default));
        Assert.Equal(first, FullAudit.Latest(config, table));
        Assert.Single(_dir.GetFiles("progress.json", SearchOption.AllDirectories));
        target.FailRead = false;
        var next = await audit.RunAsync(config, table, default);
        Assert.NotEqual(first.RunId, next.RunId);
        Assert.Empty(_dir.GetFiles("progress.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task IndependentScansDetectChangedMissingExtraAndMaskKeys()
    {
        var config = CreateConfig(Path.Combine(_dir.FullName,"audit.db"));
        var target = new Target();
        using var registry = ConnectorRegistry.Create([new FakeSourceAdapter()],target);
        var audit = new FullAudit(registry);
        var table = config.Tables.Single();
        var report = await audit.RunAsync(config,table,default);
        Assert.Equal(1,report.Counts.Changed);
        Assert.Equal(1,report.Counts.Extra);
        Assert.Equal(1,report.Counts.Missing);
        var page = FullAudit.Page(config,table,1);
        Assert.Equal(3,page.Items.Count);
        foreach (var kind in new[] { "Missing", "Extra", "Changed" })
            Assert.Equal(kind, Assert.Single(FullAudit.Page(config,table,1,kind).Items).Kind);
        Assert.Throws<ArgumentOutOfRangeException>(() => FullAudit.Page(config, table, 1, "../"));
        Assert.All(page.Items,x=>Assert.Equal(64,x.KeyReference.Length));
        Assert.Empty(FullAudit.Page(config,table,2).Items);
        Assert.Empty(target.StreamLoads);
    }
}
