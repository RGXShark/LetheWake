using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Sink.Doris;
using LetheWake.Sources.MySql;
using LetheWake.Storage.Sqlite;
using MySqlConnector;

internal static class ConcurrentSoak
{
    const int Rows=100_000;
    const int Changed=5_000;
    private static string Db => IsolatedRun.Database;
    public static async Task RunAsync(string[] args)
    {
        int Arg(int n,int fallback) => args.Length<=n ? fallback : int.Parse(args[n],CultureInfo.InvariantCulture);
        var rounds=Arg(1,120);
        var delay=Arg(2,0);
        var pause=Arg(3,500);
        if(rounds is <1 or >5000 || delay is <0 or >5000 || pause is <0 or >60000)
            throw new ArgumentOutOfRangeException("rounds, delayMs or pauseMs");
        var sourceCs=new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_MYSQL") ?? "");
        if(sourceCs.Server!="127.0.0.1" || sourceCs.Database!="lw_qa" || sourceCs.Port!=23306)
            throw new InvalidOperationException("Requires local 23306/lw_qa test instance.");
        using var limit=new CancellationTokenSource(TimeSpan.FromHours(4));
        var ct=limit.Token;
        await using var mysql=new MySqlConnection(sourceCs.ConnectionString);
        await using var doris=new MySqlConnection("Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;");
        await mysql.OpenAsync(ct);
        await doris.OpenAsync(ct);
        var id=Guid.NewGuid().ToString("N")[..8];
        var suffixes=new[]{"a","b"};
        var tables=suffixes.Select(s=>new TableSyncConfig
        {
            Name=$"hot_{s}_{id}", SourceName="qa", SourceTable=$"LW_PERF_HOT_{s}_{id}",
            TargetTable=$"lw_perf_hot_{s}_{id}", Columns=["ID","QTY","UPDATED"],
            PrimaryKeys=["ID"], UpdateTimeColumn="UPDATED", Parallelism=2, WriteParallelism=2,
            BatchRowCount=Changed, MaxBatchBytes=2*1024*1024, LookbackSeconds=0
        }).ToList();
        var cfg=new LetheWakeConfig
        {
            ProjectName="perf_"+id, StateDbPath=Path.Combine(AppContext.BaseDirectory,"soak_"+id+".db"),
            Sources=new(){["qa"]=new SourceConnectionConfig{Kind=SourceKind.MySql,ConnectionStringEnv="LW_QA_MYSQL"}},
            Doris=new DorisSinkConfig { QueryHost="127.0.0.1",QueryPort=29030, Database=Db,Username="root",
                FeHttpEndpoints="http://127.0.0.1:28030",BeHttpEndpoints="http://127.0.0.1:28040",
                DirectToBe=true,MaxRetries=0,HttpTimeoutSeconds=120,Compression=CompressionKind.Zstd },
            Tables=tables
        };
        await Exec(doris,$"CREATE DATABASE IF NOT EXISTS {Db}",ct);
        foreach(var t in tables)
        {
            await Exec(mysql,$"CREATE TABLE {t.SourceTable} LIKE LW_PERF_ROWS_10M",ct);
            await Exec(mysql,$"INSERT INTO {t.SourceTable} SELECT * FROM LW_PERF_ROWS_10M WHERE ID<={Rows}",ct);
            await Exec(doris,$"CREATE TABLE {Db}.{t.TargetTable} (ID BIGINT NOT NULL,QTY INT NOT NULL,UPDATED DATETIME(6) NOT NULL) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 2 PROPERTIES (\"replication_num\"=\"1\",\"enable_unique_key_merge_on_write\"=\"true\")",ct);
        }

        using var handler=new MeasureHandler(delay);
        using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(120)};
        using var sink=new DorisStreamLoadSink(http);
        var journal=new SqliteStateStore(cfg.StateDbPath);
        await journal.InitializeAsync(ct);
        var progress=new ProgressRecorder();
        var engine=new SyncEngineService([new MySqlSourceAdapter()],sink,journal,progress:progress);
        using var process=Process.GetCurrentProcess();
        using var stopSampling=new CancellationTokenSource();
        var elapsed=Stopwatch.StartNew();
        var metrics=new List<object>();
        var cycleDurations=new List<double>();
        var watermarks=new Dictionary<string,DateTimeOffset>();
        var samples=0;long maxQueries=0,maxHeap=0,peakSourceLag=0,confirmedRows=0;
        string? failure=null;
        await using var observer=new MySqlConnection(sourceCs.ConnectionString);
        await observer.OpenAsync(ct);
        var sample=Task.Run(async ()=>{
            while(!stopSampling.IsCancellationRequested)
            {
                await using var q=new MySqlCommand("SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID<>CONNECTION_ID() AND DB='lw_qa' AND COMMAND='Query' AND INFO LIKE '%LW_PERF_HOT_%'",observer);
                maxQueries=Math.Max(maxQueries,Convert.ToInt64(await q.ExecuteScalarAsync(ct)));
                maxHeap=Math.Max(maxHeap,GC.GetTotalMemory(false));
                samples++;
                await Task.Delay(100);
            }
        });
        var filesDir=IsolatedRun.Evidence;
        var log=Path.Combine(filesDir,"lw_perf_soak_"+id+".json");
        Console.WriteLine($"START dual table {id} rounds={rounds}, pauseMs={pause}, artificialDelayMs={delay} report={log}");
        var success=0;
        int open=0,pending=0;
        try
        {
            for(var round=0;round<=rounds;round++)
            {
                var full=round==0;
                progress.NewCycle();
                if(!full)
                {
                    if(pause>0)await Task.Delay(pause,ct);
                    // Same key range every round. Exactly 5,000 committed changes per
                    // table, so the outstanding work is known even before ack.
                    foreach(var t in tables)
                    {
                        await Exec(mysql,$"UPDATE {t.SourceTable} SET QTY=QTY+1, UPDATED=CURRENT_TIMESTAMP(6) WHERE ID<={Changed}",ct);
                    }
                }
                var before=Stopwatch.GetTimestamp();
                var reports=await Task.WhenAll(tables.Select(t=>engine.RunTableSyncAsync(cfg,t,full?SyncMode.Full:SyncMode.Incremental,ct)));
                var cycle=Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                if(!full)cycleDurations.Add(cycle);
                var expected=full ? Rows : Changed;
                var done=reports.Sum(r=>r.RowsLoaded);
                confirmedRows+=done;
                var lag=(long)expected*tables.Count-done;
                peakSourceLag=Math.Max(peakSourceLag,lag);
                var drained=true;
                foreach(var t in tables)
                {
                    var plan=TablePlan.Create(cfg,t).Identity;
                    var wm=await journal.GetCheckpointAsync(plan,ct);
                    var pos=wm?.LastUpdateTime;
                    if(pos is null || watermarks.TryGetValue(t.Name,out var last)&&pos<last)drained=false;
                    if(pos is { } actual)watermarks[t.Name]=actual;
                    open=Math.Max(open,(await journal.GetOpenBatchesAsync(plan,ct)).Count);
                    pending=Math.Max(pending,(await journal.GetPendingAsync(plan,ct)).Count);
                }
                var valid=drained && lag==0 && pending==0 && open==0 && reports.All(r=>r.Succeeded&&r.RowsRead==expected&&r.RowsLoaded==expected);
                metrics.Add(new{round,ms=cycle,valid,read=reports.Sum(r=>r.RowsRead),loaded=done,remaining=lag,open,pending,
                    workingMiB=process.WorkingSet64/1048576d, managedMiB=GC.GetTotalMemory(false)/1048576d});
                if(!valid)
                {
                    failure=JsonSerializer.Serialize(reports);
                    break;
                }
                ++success;
                if(round%25==0||round==rounds) Console.WriteLine($"round={round} dualCycleMs={cycle:F1} confirmed={done} pending={pending} open={open} seconds={elapsed.Elapsed.TotalSeconds:F1}");
            }
        }
        finally
        {
            elapsed.Stop();stopSampling.Cancel();await sample;
        }
        var audit=new List<object>();
        var equal=true;
        foreach(var t in tables)
        {
            var src=await Hash(mysql,t.SourceTable,ct);
            var dest=await Hash(doris,$"{Db}.{t.TargetTable}",ct);
            equal &= src==dest && src.Count==Rows;
            audit.Add(new{t.Name,src.Count,src.Hash,targetRows=dest.Count,targetHash=dest.Hash});
        }
        process.Refresh();
        var result=new
        {
            id,version=typeof(SyncEngineService).Assembly.ManifestModule.ModuleVersionId,utc=DateTime.UtcNow,
            success=success==rounds+1&&equal,completedCyclesIncludingFull=success,rounds,pauseMs=pause,
            artificialWriteDelayMs=delay,sourceRowsPerTable=Rows,updatedPerCyclePerTable=Changed,confirmedRows,
            elapsedSeconds=elapsed.Elapsed.TotalSeconds,incrementalCycleP50ms=P(cycleDurations,.5),incrementalCycleP95ms=P(cycleDurations,.95),
            putP50ms=P(handler.Durations,.50),putP95ms=P(handler.Durations,.95),putMaxMs=P(handler.Durations,1),
            httpPuts=handler.Durations.Count,expectedHttpPuts=2*Rows/Changed+2*rounds,maxParallelPuts=handler.MaxParallel,retriesDisabled=true,
            maxActiveMySqlQueries=maxQueries,samples,peakWorkingSetMiB=process.PeakWorkingSet64/1048576d,peakManagedMiB=maxHeap/1048576d,
            maxReadNotVisibleRows=progress.Peak,largestEndOfCycleShortfall=peakSourceLag,maxEndOfCycleUnresolvedBatches=open,maxEndOfCyclePendingOperations=pending,
            failure,handler.FirstFailure,audit,metrics
        };
        File.WriteAllText(log,JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine($"END ok={result.success} cycles={success} p95={result.incrementalCycleP95ms:F1}ms put95={result.putP95ms:F1}ms peak={result.peakWorkingSetMiB:F1}MiB mysql={maxQueries} peakReadUnconfirmed={progress.Peak} equal={equal} file={log}");
        if(!result.success){Console.WriteLine(failure);Environment.ExitCode=2;}
    }
    static async Task Exec(MySqlConnection conn,string sql,CancellationToken ct)
    {
        await using var cmd=new MySqlCommand(sql,conn){CommandTimeout=120};await cmd.ExecuteNonQueryAsync(ct);
    }
    static double P(IEnumerable<double> times,double p)
    {
        var sorted=times.OrderBy(v=>v).ToArray();
        return sorted.Length>0 ? sorted[(int)Math.Ceiling(sorted.Length*p)-1] : 0;
    }
    static async Task<(int Count,string Hash)> Hash(MySqlConnection conn,string table,CancellationToken ct)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var cmd=new MySqlCommand($"SELECT ID,QTY,UPDATED FROM {table} ORDER BY ID",conn){CommandTimeout=120};
        await using var r=await cmd.ExecuteReaderAsync(ct);
        int n=0;
        while(await r.ReadAsync(ct))
        {
            hash.AppendData(BitConverter.GetBytes(r.GetInt64(0)));
            hash.AppendData(BitConverter.GetBytes(r.GetInt32(1)));
            hash.AppendData(BitConverter.GetBytes(r.GetDateTime(2).Ticks));
            n++;
        }
        return (n,Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
    sealed class ProgressRecorder : IProgressSink
    {
        readonly Dictionary<string,(long Read,long Visible)> _rows=[];
        readonly Lock _gate=new();
        public long Peak {get;private set;}
        public void NewCycle(){lock(_gate)_rows.Clear();}
        public void Report(string table,string stage,long rows)
        {
            lock(_gate)
            {
                var old=_rows.GetValueOrDefault(table);
                if(stage is "read" or "prepared" or "remote")old.Read=Math.Max(old.Read,rows);
                if(stage is "visible" or "committed")old.Visible=Math.Max(old.Visible,rows);
                _rows[table]=old;
                Peak=Math.Max(Peak,_rows.Values.Sum(v=>Math.Max(v.Read-v.Visible,0)));
            }
        }
    }
}
