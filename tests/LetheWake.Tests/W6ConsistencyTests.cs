using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Reconciliation;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

public sealed class W6ConsistencyTests
{
    private sealed class Readback : FakeDorisSink, IVerificationReader
    {
        public string Fault = "";
        public IAsyncEnumerable<RowRecord> ScanAsync(DorisSinkConfig sink, TableSyncConfig table, CancellationToken ct) =>
            ReadKeysAsync(sink, table, [], ct);

        public async IAsyncEnumerable<RowRecord> ReadKeysAsync(DorisSinkConfig sink, TableSyncConfig table,
            IReadOnlyList<string[]> keys, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (Fault == "offline") throw new TimeoutException();
            var at = new DateTime(2026,12,10,12,5,0);
            if (Fault != "missing") yield return new RowRecord([2L, Fault == "wrong" ? 24m : 25m, at.Date, at]);
            if (Fault == "not_deleted") yield return new RowRecord([3L, null, at.Date, at]);
        }
    }

    [Theory]
    [InlineData("", false, true)]
    [InlineData("wrong", false, false)]
    [InlineData("wrong", true, false)]
    [InlineData("missing", true, false)]
    [InlineData("not_deleted", true, false)]
    [InlineData("offline", false, false)]
    [InlineData("offline", true, true)]
    public async Task IncrementalVerifiesBeforeCommit(string fault, bool degrade, bool success)
    {
        var dir = Directory.CreateTempSubdirectory("lw-check-");
        var path = Path.Combine(dir.FullName,"test.db");
        try
        {
            var config = CreateConfig(path);
            var table = config.Tables.Single() with { Verification = new VerificationPolicy
                { Mode = VerificationMode.Required, AllowDegraded = degrade } };
            config = config with { Tables = [table] };
            var source = new FakeSourceAdapter();
            var target = new Readback { Fault = fault };
            var store = new SqliteStateStore(path);
            var engine = new SyncEngineService([source], target, store);
            var full = await engine.RunTableSyncAsync(config,table,SyncMode.Full,default);
            Assert.True(full.Succeeded,full.ErrorMessage);
            var old = await store.GetWatermarkAsync(config.ProjectName,table.Name,default);
            var result = await engine.RunTableSyncAsync(config,table,SyncMode.Incremental,default);
            Assert.True(success == result.Succeeded,result.ErrorMessage ?? "unexpected success");
            Assert.Equal(result.Verification, (await store.GetRecentSyncReportsAsync(table.Name,1,default)).Single().Verification);
            if (!success)
            {
                Assert.Equal(old,await store.GetWatermarkAsync(config.ProjectName,table.Name,default));
                Assert.Equal(0,source.AckCount);
                Assert.Equal(fault == "offline" ? VerificationState.Unavailable : VerificationState.Mismatch,
                    result.Verification!.State);
                var writes = target.StreamLoads.Count;
                target.Fault = "";
                var retry = await new SyncEngineService([source],target,new SqliteStateStore(path))
                    .RunTableSyncAsync(config,table,SyncMode.Incremental,default);
                Assert.True(retry.Succeeded,retry.ErrorMessage);
                Assert.Equal(writes,target.StreamLoads.Count);
            }
            else
            {
                Assert.Equal(fault == "offline" ? VerificationState.Deferred : VerificationState.ChangedKeys,
                    result.Verification!.State);
                if (fault == "") Assert.Equal(2, result.Verification.Keys);
            }
        }
        finally
        {
            TestDatabase.Release(path);
            dir.Delete(true);
        }
    }

    [Fact]
    public void MergeRejectsDuplicatesAndFindsSameCountDifferentKeys()
    {
        static ComparisonRow<long, int> R(long k, int v) => new(k,v);
        var diff = OrderedDiff.Compare([R(1,1),R(2,2)],[R(2,3),R(3,1)],Comparer<long>.Default,
            (a,b)=>a==b,(_,_)=>{},default);
        Assert.Equal(new ComparisonResult(2,2,1,1,1),diff);
        Assert.Throws<InvalidDataException>(() => OrderedDiff.Compare([R(1,1),R(1,2)],[],
            Comparer<long>.Default,(a,b)=>a==b,(_,_)=>{},default));
    }
}
