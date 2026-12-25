using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Reconciliation;
using LetheWake.Sink.Doris;
using LetheWake.Sources.MySql;
using LetheWake.Storage.Sqlite;
using MySqlConnector;

// One independent writer and one visibility observer. Neither waits on a sync cycle.
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
var ct = stop.Token;
var connect = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_MYSQL")!);
if (connect.Server != "127.0.0.1" || connect.Port != 23306 || connect.Database != "lw_qa")
    throw new InvalidOperationException("isolated_endpoint_required");
await using var src = new MySqlConnection(connect.ConnectionString);
await using var dst = new MySqlConnection("Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;");
await src.OpenAsync(ct);
await dst.OpenAsync(ct);
async Task Execute(MySqlConnection db, string sql)
{
    using var cmd = new MySqlCommand(sql, db);
    await cmd.ExecuteNonQueryAsync(ct);
}
var dbName = IsolatedRun.Database;
await Execute(dst, $"CREATE DATABASE IF NOT EXISTS {dbName}");
await Execute(dst, $"USE {dbName}");
var table = new TableSyncConfig
{
    Name="foreground", SourceTable="foreground", SourceName="my", TargetTable="foreground",
    Columns=["ID","QTY","UPDATED"], PrimaryKeys=["ID"], UpdateTimeColumn="UPDATED",
    LookbackSeconds=2, Parallelism=1, WriteParallelism=1, BatchRowCount=10000, MaxBatchBytes=1048576,
    Verification=new VerificationPolicy { Mode=VerificationMode.Required, MaxRowsPerSecond=5000 }
};
var background = table with { Name="background_data",SourceTable="background_data",TargetTable="background_data" };
var cfg = new LetheWakeConfig
{
    ProjectName="qa",StateDbPath=Path.Combine(IsolatedRun.Evidence,"comparison.db"),
    Sources=new(){["my"]=new SourceConnectionConfig{Kind=SourceKind.MySql,ConnectionStringEnv="LW_QA_MYSQL"}},
    Doris=new DorisSinkConfig { QueryHost="127.0.0.1", QueryPort=29030, Database=dbName,Username="root",
        FeHttpEndpoints="http://127.0.0.1:28030",BeHttpEndpoints="http://127.0.0.1:28040",
        DirectToBe=true,MaxRetries=0,Compression=CompressionKind.None },
    Tables=[table,background]
};
var file = Path.Combine(IsolatedRun.Evidence,"comparison.json");
await File.WriteAllTextAsync(file,JsonSerializer.Serialize(cfg,new JsonSerializerOptions
    { Converters={ new JsonStringEnumConverter() } }),ct);
using var sink = new DorisStreamLoadSink();
var engine = new SyncEngineService([new MySqlSourceAdapter()],sink,new SqliteStateStore(cfg.StateDbPath));
var digits="("+string.Join(" UNION ALL ",Enumerable.Range(0,10).Select(i=>$"SELECT {i} n"))+")";
foreach(var t in cfg.Tables)
{
    await Execute(src,$"CREATE TABLE {t.Name} (ID BIGINT PRIMARY KEY,QTY INT NOT NULL,UPDATED DATETIME(6) NOT NULL, INDEX by_time(UPDATED))");
    await Execute(src,$"INSERT INTO {t.Name} SELECT a.n*1000+b.n*100+c.n*10+d.n,7,'2024-01-01' FROM {digits} a CROSS JOIN {digits} b CROSS JOIN {digits} c CROSS JOIN {digits} d");
    await Execute(dst,$"CREATE TABLE {t.Name} (ID BIGINT NOT NULL,QTY INT NOT NULL,UPDATED DATETIME(6) NOT NULL) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 1 PROPERTIES ('replication_num'='1','enable_unique_key_merge_on_write'='true')");
    var report=await engine.RunTableSyncAsync(cfg,t,SyncMode.Full,ct);
    if(!report.Succeeded || report.RowsLoaded!=10000) throw new Exception(report.ErrorMessage);
    await Execute(dst,$"UPDATE {t.Name} SET QTY=11 WHERE ID=7");
}
async Task Audit(string mode)
{
    if(mode=="baseline")return;
    var t=mode=="other"?background:table;
    AuditSummary? summary;
    if(mode=="cli")
    {
        var info=new ProcessStartInfo("dotnet") { WorkingDirectory=IsolatedRun.Evidence, UseShellExecute=false,
            CreateNoWindow=true,RedirectStandardOutput=true,
            ArgumentList={ args[0],"recovery","compare","--config",file,"--table",t.Name } };
        using var child=Process.Start(info)!;
        using var cancel=ct.Register(()=>{if(!child.HasExited)child.Kill(true);});
        await child.StandardOutput.ReadToEndAsync(ct);
        await child.WaitForExitAsync(ct);
        if(child.ExitCode!=0)throw new Exception("comparison_child_failed");
        summary=FullAudit.Latest(cfg,t);
    }
    else summary=await engine.Audit.RunAsync(cfg,t,ct);
    if(summary is not {Complete:true,Counts.Changed:>=1})throw new Exception("comparison_missed_change");
}

const int events = 32, cadence = 200;
var samples = new Dictionary<string,List<double>>();
var offset = 20000;
for (var round=0;round<=3;round++)
{
    foreach(var mode in new[]{"baseline","other","same","cli"})
    {
        var first=offset;
        offset+=events;
        var committed=new long[events];
        var seen=new long[events];
        var watch=Stopwatch.StartNew();
        async Task Write()
        {
            for(var i=0;i<events;i++)
            {
                var delay=cadence*i-watch.ElapsedMilliseconds;
                if(delay>0)await Task.Delay((int)delay,ct);
                await Execute(src,$"INSERT INTO foreground VALUES ({first+i},8,NOW(6))");
                Volatile.Write(ref committed[i],Stopwatch.GetTimestamp());
            }
        }
        async Task Observe()
        {
            var next=0;
            while(next<events)
            {
                if(watch.Elapsed.TotalSeconds>45)throw new Exception("visibility_timeout");
                using var command=new MySqlCommand($"SELECT ID FROM foreground WHERE ID>={first} AND ID<{offset} AND QTY=8 ORDER BY ID",dst);
                await using(var r=await command.ExecuteReaderAsync(ct))
                {
                    while(await r.ReadAsync(ct))
                    {
                        int i=checked((int)r.GetInt64(0)-first);
                        if(Volatile.Read(ref committed[i])!=0 && seen[i]==0){seen[i]=Stopwatch.GetTimestamp();next++;}
                    }
                }
                await Task.Delay(40,ct);
            }
        }
        var writer=Write();
        var observer=Observe();
        var comparison=Audit(mode);
        int rejected=0;
        while(!observer.IsCompleted)
        {
            var sync=await engine.RunTableSyncAsync(cfg,table,SyncMode.Incremental,ct);
            if(!sync.Succeeded || sync.Verification?.State!=VerificationState.ChangedKeys)
            {
                Console.WriteLine(sync.ErrorMessage);
                if(++rejected>=3)throw new Exception("incremental_rejected");
            }
            await Task.Delay(100,ct);
        }
        await Task.WhenAll(comparison,writer,observer);
        var latency=committed.Zip(seen,(a,b)=>Stopwatch.GetElapsedTime(a,b).TotalMilliseconds).ToArray();
        var sorted=latency.Order().ToArray();
        var p95=sorted[(int)Math.Ceiling(events*.95)-1];
        var p99=sorted[(int)Math.Ceiling(events*.99)-1];
        var sample=new {mode,round,latency,p95,p99,rejected,writerMs=Stopwatch.GetElapsedTime(committed[0],committed[^1]).TotalMilliseconds,
            totalMs=watch.ElapsedMilliseconds,peakBytes=Process.GetCurrentProcess().PeakWorkingSet64};
        Console.WriteLine(JsonSerializer.Serialize(sample));
        if(rejected>0)throw new Exception("rejected");
        if(round==0) continue;
        if(!samples.TryGetValue(mode,out var list)) samples[mode]=list=[];
        list.Add(p95);
    }
}
var median=samples.ToDictionary(p=>p.Key,p=>p.Value.Order().ElementAt(1));
Console.WriteLine(JsonSerializer.Serialize(median));
if (median.Values.Any(ms => ms > median["baseline"] * 1.1))
{
    Console.Error.WriteLine("p95_budget_exceeded");
    Environment.ExitCode = 1;
}
