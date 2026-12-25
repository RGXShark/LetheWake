using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Sink.Doris;
using LetheWake.Sources.MySql;
using LetheWake.Storage.Sqlite;
using MySqlConnector;

var matrix = args.Length == 5 && args[2] == "w4";
var readers = matrix ? int.Parse(args[3], CultureInfo.InvariantCulture) : 4;
if (readers is not (1 or 4)) throw new ArgumentOutOfRangeException(nameof(readers));
var writers = readers == 1 ? 1 : 2;
var compression = matrix ? Enum.Parse<CompressionKind>(args[4]) : CompressionKind.Zstd;
var sourceName = matrix ? "LW_PERF_ROWS_1M" : "LW_PERF_ROWS_10M";
var targetDb = IsolatedRun.Database;
long count = matrix ? 1_000_000 : 10_000_000;
long expectedQty = count / 1000 * 499500;
const long chunk = 100_000;
var version = typeof(SyncEngineService).Assembly.ManifestModule.ModuleVersionId;
var isBaseline = typeof(TableSyncConfig).GetProperty("Transforms") is null;
var mode = args.FirstOrDefault();
#if CURRENT
if (mode == "wide")
{
    await WideBench.RunAsync(args[1]);
    return;
}
#endif
if(mode=="soak")
{
    await ConcurrentSoak.RunAsync(args);
    return;
}
var delay = args.Length > 1 ? int.Parse(args[1],CultureInfo.InvariantCulture) : 0;
if (mode is not ("seed" or "baseline" or "current" or "transform") || delay < 0 || delay > 2000 ||
    (mode == "baseline" && !isBaseline) || (mode is "current" or "transform" && isBaseline))
    throw new InvalidOperationException("incompatible_benchmark_binaries");
var configDb = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_MYSQL") ?? "");
if (configDb.Server != "127.0.0.1" || configDb.Database != "lw_qa" || configDb.Port != 23306)
    throw new InvalidOperationException("This isolated benchmark accepts only the local 23306/lw_qa test instance.");
var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(35));
var ct=deadline.Token;
await using var sourceConn = new MySqlConnection(configDb.ConnectionString);
await sourceConn.OpenAsync(ct);
async Task Exec(MySqlConnection db, string sql)
{
    await using var cmd = new MySqlCommand(sql,db){CommandTimeout=240};
    await cmd.ExecuteNonQueryAsync(ct);
}
async Task<long> Scalar(MySqlConnection db,string sql)
{
    await using var cmd = new MySqlCommand(sql,db){CommandTimeout=300};
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture);
}
async Task<(long Count,long IdSum,long QtySum,long Bad)> Verify(MySqlConnection db,string tbl)
{
    await using var cmd = new MySqlCommand($"SELECT COUNT(*),SUM(ID),SUM(QTY),SUM(CASE WHEN QTY=MOD(ID,1000) AND UPDATED='2026-12-01 00:00:00' THEN 0 ELSE 1 END) FROM {tbl}",db){CommandTimeout=300};
    await using var r = await cmd.ExecuteReaderAsync(ct);
    await r.ReadAsync(ct);
    long Number(int index) => r.IsDBNull(index)?0:Convert.ToInt64(r.GetValue(index),CultureInfo.InvariantCulture);
    return (Number(0),Number(1),Number(2),Number(3));
}

if (mode == "seed")
{
    var sw=Stopwatch.StartNew();
    await Exec(sourceConn, $"CREATE TABLE IF NOT EXISTS {sourceName} (ID BIGINT PRIMARY KEY,QTY INT NOT NULL, UPDATED DATETIME(6) NOT NULL) ENGINE=InnoDB");
    var max = await Scalar(sourceConn,$"SELECT COALESCE(MAX(ID),0) FROM {sourceName}");
    if (max>count || max%chunk!=0 || max!=await Scalar(sourceConn,$"SELECT COUNT(*) FROM {sourceName}"))
        throw new InvalidOperationException("Unexpected existing synthetic fixture, refusing to overwrite.");
    var digits = "("+string.Join(" UNION ALL ",Enumerable.Range(0,10).Select(i=>$"SELECT {i} AS d"))+")";
    for(var offset=max;offset<count;offset+=chunk)
    {
        var expression=$"({offset}+a.d*10000+b.d*1000+c.d*100+d.d*10+e.d+1)";
        await Exec(sourceConn, $"INSERT INTO {sourceName} (ID,QTY,UPDATED) SELECT {expression} AS ID,MOD({expression},1000),'2026-12-01 00:00:00' FROM {digits} a CROSS JOIN {digits} b CROSS JOIN {digits} c CROSS JOIN {digits} d CROSS JOIN {digits} e ORDER BY ID");
        if ((offset+chunk)%1_000_000==0) Console.WriteLine($"Seeded {offset+chunk} in {sw.Elapsed.TotalSeconds:F2}s");
    }
    var result=await Verify(sourceConn,sourceName);
    Console.WriteLine($"MySQL synthetic baseline {result}");
    if(result!=(count,count*(count+1)/2,expectedQty,0L)) throw new Exception("Invalid seed");
    return;
}
if(await Scalar(sourceConn,$"SELECT COALESCE(MAX(ID),0) FROM {sourceName}")!=count)
    throw new InvalidOperationException("Seed first.");
await using var targetConn = new MySqlConnection("Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;ConnectionTimeout=10;");
await targetConn.OpenAsync(ct);
await Exec(targetConn,$"CREATE DATABASE IF NOT EXISTS {targetDb}");
var name = "lw_perf_"+mode+"_"+Guid.NewGuid().ToString("N")[..8];
var target = $"{targetDb}.{name}";
var quantityType = mode == "transform" ? "BIGINT" : "INT";
await Exec(targetConn,$"CREATE TABLE {target} (ID BIGINT NOT NULL,QTY {quantityType} NOT NULL,UPDATED DATETIME(6) NOT NULL) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 4 PROPERTIES (\"replication_num\"=\"1\",\"enable_unique_key_merge_on_write\"=\"true\")");
var table = new TableSyncConfig { Name=name,SourceName="qa",SourceTable=sourceName,TargetTable=name,
    Columns=["ID","QTY","UPDATED"],PrimaryKeys=["ID"],UpdateTimeColumn="UPDATED",Parallelism=readers,
    WriteParallelism=writers,MaxBatchBytes=8*1024*1024,BatchRowCount=50000 };
#if CURRENT
if (mode == "transform")
{
    table = table with { Transforms = [new("lethewake.convert", JsonSerializer.SerializeToElement(new { column = "QTY", type = "Int64" }))] };
}
#endif
var cfg = new LetheWakeConfig { ProjectName="perf",StateDbPath=Path.Combine(AppContext.BaseDirectory,name+".db"),
    Sources=new(){["qa"]=new SourceConnectionConfig{Kind=SourceKind.MySql,ConnectionStringEnv="LW_QA_MYSQL",CommandTimeoutSeconds=600}},
    Doris=new DorisSinkConfig {QueryHost="127.0.0.1",QueryPort=29030,Database=targetDb,Username="root",
        FeHttpEndpoints="http://127.0.0.1:28030",BeHttpEndpoints="http://127.0.0.1:28040",
        DirectToBe=true,MaxRetries=0,HttpTimeoutSeconds=180,Compression=compression},
    Tables=[table] };
using var metric=new MeasureHandler(delay);
using var http = new HttpClient(metric){Timeout=TimeSpan.FromSeconds(180)};
using var sink = new DorisStreamLoadSink(http);
var engine = new SyncEngineService([new MySqlSourceAdapter()],sink,new SqliteStateStore(cfg.StateDbPath));
var process=Process.GetCurrentProcess();
#if CURRENT
var diagnostics = new LetheWake.Core.Diagnostics.RunDiagnosticsCollector();
if (matrix) engine.AttachRunDiagnostics(diagnostics);
#endif
using var meter = new System.Diagnostics.Metrics.MeterListener();
var waits = new ConcurrentBag<double>();
long reserved = 0, peakReserved = 0, encoded = 0;
int? peakDepth = null;
if (matrix)
{
    meter.InstrumentPublished = (i,l) => { if (i.Meter.Name == "LetheWake.Pipelines") l.EnableMeasurementEvents(i); };
    meter.SetMeasurementEventCallback<double>((i,v,_,_) => { if (i.Name == "lethewake.channel.enqueue") waits.Add(v); });
    meter.SetMeasurementEventCallback<int>((i,v,_,_) => {
        if (i.Name == "lethewake.channel.depth") lock (meter) peakDepth = Math.Max(peakDepth ?? 0,v);
    });
    meter.SetMeasurementEventCallback<long>((i,v,_,_) => {
        if (i.Name == "lethewake.batch.encoded") Interlocked.Add(ref encoded,v);
        if (i.Name == "lethewake.buffers.reserved") lock (meter) peakReserved = Math.Max(peakReserved,reserved += v);
    });
    meter.Start();
}
using var cancel = new CancellationTokenSource();
var maxConnections=0L;
long maxHeap=0;
int samples=0;
var sampler=Task.Run(async ()=>{
    while(!cancel.IsCancellationRequested)
    {
        maxHeap=Math.Max(maxHeap,GC.GetTotalMemory(false));
        maxConnections=Math.Max(maxConnections,await Scalar(sourceConn,$"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID<>CONNECTION_ID() AND DB='lw_qa' AND COMMAND='Query' AND INFO LIKE '%{sourceName}%'"));
        samples++;
        await Task.Delay(100);
    }
});
Console.WriteLine($"Run {mode} id={target} coreMvid={version}, synthetic MySQL to Doris");
var allocated = GC.GetTotalAllocatedBytes(true);
var cpu = process.TotalProcessorTime;
var clock=Stopwatch.StartNew();
var report=await engine.RunTableSyncAsync(cfg,table,SyncMode.Full,ct);
clock.Stop();
cpu = process.TotalProcessorTime - cpu;
allocated = GC.GetTotalAllocatedBytes(true) - allocated;
cancel.Cancel();
await sampler;
process.Refresh();
var verified=await Verify(targetConn,target);
var elapsed = metric.Durations.OrderBy(n=>n).ToArray();
double P(double p) => elapsed.Length==0?0:elapsed[(int)Math.Ceiling(p*elapsed.Length)-1];
var ok = report.Succeeded && report.RowsRead==count && report.RowsLoaded==count && verified==(count,count*(count+1)/2,expectedQty,0L);
var output=new { mode, version, target, utc=DateTime.UtcNow, readerLimit=readers,writerLimit=writers, batchRows=50000,compression=compression.ToString(),
    cpuSeconds=cpu.TotalSeconds, peakReserved, peakDepth, enqueueMs=waits.ToArray(), putP99ms=P(.99),
    remoteLoadMs=metric.RemoteMs.ToArray(), wireBytes=metric.Bytes,
#if CURRENT
    stages=diagnostics.ListRuns(null).FirstOrDefault()?.StageSummaries,
    rawBytes=encoded,
#endif
    artificialWriteDelayMs=delay, report, Success=ok,seconds=clock.Elapsed.TotalSeconds, rowsPerSecond=report.RowsLoaded/clock.Elapsed.TotalSeconds,
    allocatedMiB=allocated/1048576d, peakWorkingSetMiB=process.PeakWorkingSet64/1048576d, peakManagedMiB=maxHeap/1048576d, maxActiveMySqlQueries=maxConnections,samples,
    httpPuts=elapsed.Length, putP50ms=P(.50), putP95ms=P(.95), putMaxMs=P(1),retriesDisabled=true,
    maxParallelPuts=metric.MaxParallel, loaded=verified.Count, sumId=verified.IdSum, sumQty=verified.QtySum, badRows=verified.Bad,
    lastFailure=metric.FirstFailure };
var json=JsonSerializer.Serialize(output,new JsonSerializerOptions{WriteIndented=true});
var file=Path.Combine(IsolatedRun.Evidence, name + ".json");
File.WriteAllText(file,json);
Console.WriteLine(json);
Console.WriteLine(Path.GetFullPath(file));
if(!ok)Environment.ExitCode=2;

internal sealed class MeasureHandler(int delay) : DelegatingHandler(new SocketsHttpHandler{AllowAutoRedirect=false,UseProxy=false})
{
    public ConcurrentBag<double> Durations {get;}=[];
    public string? FirstFailure;
    private int _parallel;
    public int MaxParallel;
    public long Bytes;
    public ConcurrentBag<long> RemoteMs { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if(request.RequestUri?.Host!="127.0.0.1" || request.RequestUri.Port is not (28040 or 28030)) throw new InvalidOperationException("Unexpected target");
        if(request.Method!=HttpMethod.Put)return await base.SendAsync(request,token);
        var current=Interlocked.Increment(ref _parallel);
        lock(Durations)MaxParallel=Math.Max(current,MaxParallel);
        var start=Stopwatch.GetTimestamp();
        try
        {
            if(delay>0)await Task.Delay(delay,token);
            var response=await base.SendAsync(request,token);
            var body=await response.Content.ReadAsStringAsync(token);
            Interlocked.Add(ref Bytes, request.Content?.Headers.ContentLength ?? 0);
            if (response.IsSuccessStatusCode && body.TrimStart().StartsWith('{'))
            {
                using var receipt = JsonDocument.Parse(body);
                if (receipt.RootElement.TryGetProperty("LoadTimeMs", out var ms) && ms.TryGetInt64(out var value))
                    RemoteMs.Add(value);
            }
            if(FirstFailure is null && body.Contains("\"Fail\""))
            {
                using var doc=JsonDocument.Parse(body);
                if(doc.RootElement.TryGetProperty("Message",out var msg))Interlocked.CompareExchange(ref FirstFailure,msg.GetString(),null);
            }
            return response;
        }
        finally
        {
            Durations.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Interlocked.Decrement(ref _parallel);
        }
    }
}
