using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using LetheWake.Sources.MySql;
using LetheWake.Sources.Oracle;
using LetheWake.Storage.Sqlite;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;
#if CURRENT
using LetheWake.Core.Plugins;
using LetheWake.Contracts.Plugins.V1;
#endif

Console.OutputEncoding = new UTF8Encoding(false);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
const string runCommand = "tests/Integration/Run-Isolated.ps1 -SkipPerf # scenario ";
var cases = args.Length == 0 ? new[] { "mysql", "oracle", "mlog" } : args;
if (cases.Any(x => x is not ("mysql" or "oracle" or "mlog" or "mysql-cold" or "oracle-cold" or "mysql-window" or "oracle-window" or "mlog-purge"))) return 2;
if (cases.Contains("mlog")) cases = [.. cases, "mlog-gap"];
#if CURRENT
foreach (var name in new[] { "mysql", "oracle" })
    if (cases.Contains(name)) cases = [.. cases, name + "-transform"];
#endif
var failures = new List<string>();
foreach (var scenario in cases)
{
    var runId = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
    var source = "LW_LIVE_" + runId;
    var target = "lw_live_" + runId.ToLowerInvariant();
    var clock = Stopwatch.StartNew();
    var current = "preflight";
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var ct = timeout.Token;
    void Trace(string what, object? value = null)
    {
        Console.WriteLine($"[{scenario} {runId} {clock.Elapsed.TotalSeconds:F2}s] {what}" +
            (value is null ? "" : " " + JsonSerializer.Serialize(value, json)));
    }
    void Step(string title)
    {
        current = title;
        Trace("BEGIN " + title);
    }
    void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    async Task Exec(DbConnection c, string sql, CancellationToken token)
    {
        await using var cmd=c.CreateCommand();
        cmd.CommandTimeout=30;
        cmd.CommandText=sql;
        await cmd.ExecuteNonQueryAsync(token);
    }
    // Only print generic errors or the actual report, never an input connection string.
    try
    {
        var isOracle = !scenario.StartsWith("mysql",StringComparison.Ordinal);
        var isCold = scenario.EndsWith("-cold",StringComparison.Ordinal);
        var isWindow = scenario.EndsWith("-window",StringComparison.Ordinal);
        var isPurge = scenario == "mlog-purge";
        var isGap = scenario == "mlog-gap";
        var isLog = scenario == "mlog" || isPurge || isGap;
        var env = isOracle ? "LW_QA_ORA" : "LW_QA_MYSQL";
        var raw = Environment.GetEnvironmentVariable(env) ?? string.Empty;
        Require(!string.IsNullOrWhiteSpace(raw), "Required environment variable missing: " + env);
        if (isOracle)
        {
            var b = new OracleConnectionStringBuilder(raw);
            var addr = b.DataSource.Trim().TrimStart('/').ToUpperInvariant();
            Require(b.UserID.ToUpperInvariant() == "LW_QA" && addr=="127.0.0.1:21521/FREEPDB1",
                "Oracle endpoint must be LW_QA on 127.0.0.1:21521/FREEPDB1");
        }
        else
        {
            var b = new MySqlConnectionStringBuilder(raw);
            Require(b.Server=="127.0.0.1" && b.Port==23306 && b.Database=="lw_qa" && b.UserID=="lw_qa",
                "MySQL endpoint must be lw_qa on 127.0.0.1:23306/lw_qa");
        }
        var dbPath = Path.Combine(AppContext.BaseDirectory, $"live-{runId}.db");
        var table = new TableSyncConfig {
            Name = scenario + "_orders", PipelineId = scenario + "_" + runId, SourceName=scenario, SourceTable=source,
            TargetTable="ods_orders", PrimaryKeys=["ID"], PartitionColumn="CREATED", UpdateTimeColumn="UPDATED",
            Columns=["ID","CREATED","QTY","NOTE","WIDE_NUMBER","UPDATED"],
            ChecksumNumericColumn="QTY", ChecksumColumns=["ID","CREATED","QTY","NOTE","WIDE_NUMBER","UPDATED"],
            Parallelism=2, WriteParallelism=isWindow?1:2, BatchRowCount=2, LookbackSeconds=isWindow?0:120, MaxBatchBytes=1048576,
            IncrementalStrategy=isLog ? IncrementalStrategy.OracleMlog : IncrementalStrategy.UpdateTime,
            Initialization=isLog ? InitializationMode.FromSequence : InitializationMode.RequireFull,
            InitialSequence=isLog ? 0L : null, OracleMlogTable=isLog?"MLOG$_"+source:null, MlogMaxBatchRows=isPurge?1:30,
            PurgeOracleMlogAfterSync=isPurge, DedicatedOracleMlog=isPurge
        };
        var srcCfg = new SourceConnectionConfig {
            Kind=isOracle?SourceKind.Oracle:SourceKind.MySql, ConnectionStringEnv=env, CommandTimeoutSeconds=30
        };
        var doris = new DorisSinkConfig {
            Database=target, QueryHost="127.0.0.1", QueryPort=29030, FeHttpEndpoints="http://127.0.0.1:28030",
            DirectToBe=true, BeHttpEndpoints="http://127.0.0.1:28040", Username="root", HttpTimeoutSeconds=30, MaxRetries=2
        };
        var config = new LetheWakeConfig {
            ProjectName="qa_live_"+runId, StateDbPath=dbPath, Doris=doris, Sources=new(){[scenario]=srcCfg}, Tables=[table],
            Inspection=new InspectionConfig{HotWindowDays=7,AutoHealOnMismatch=false,RefreshMvAfterHeal=false}
        };
        using var sink = new DorisStreamLoadSink();
        ISourceAdapter adapter = isOracle ? new OracleSourceAdapter() : new MySqlSourceAdapter();
        var store=new SqliteStateStore(config.StateDbPath);
        var engine = new SyncEngineService([adapter], sink, store);
        await using DbConnection src = isOracle ? new OracleConnection(raw) : new MySqlConnection(raw);
        await using var dst = new MySqlConnection(new MySqlConnectionStringBuilder {Server=doris.QueryHost, Port=(uint)doris.QueryPort,UserID=doris.Username, ConnectionTimeout=5, Pooling=false}.ConnectionString);
        await src.OpenAsync(ct);
        await dst.OpenAsync(ct);
        bool srcOwned=false,targetOwned=false,logOwned=false;
        Trace("isolated names",new{source, target,dbPath});
        try
        {
            Step("create isolated source and target");
            await Exec(dst,$"CREATE DATABASE {target}",ct);
            targetOwned=true;
            await Exec(src,isOracle
                ? $"CREATE TABLE {source} (ID NUMBER(18,0) NOT NULL PRIMARY KEY, CREATED DATE NOT NULL, QTY NUMBER(18,2), NOTE VARCHAR2(80 CHAR), WIDE_NUMBER NUMBER(38,0), UPDATED TIMESTAMP(6))"
                : $"CREATE TABLE {source} (ID BIGINT NOT NULL PRIMARY KEY, CREATED DATETIME(6) NOT NULL, QTY DECIMAL(18,2), NOTE VARCHAR(80), WIDE_NUMBER DECIMAL(38,0), UPDATED DATETIME(6)) CHARACTER SET utf8mb4",ct);
            srcOwned=true;
            if(isLog)
            {
                await Exec(src,$"CREATE MATERIALIZED VIEW LOG ON {source} WITH PRIMARY KEY, SEQUENCE (CREATED) INCLUDING NEW VALUES",ct);
                logOwned=true;
            }
            var schema=await engine.DescribeTableAsync(config,table,ct);
            Trace("source schema",schema.Columns.Select(c=>new{c.Name,c.CanonicalType,c.Precision,c.Scale}));
            var ddl=DorisSqlWriter.WriteCreateTableDdl(target,table,schema).Replace("PROPERTIES (","PROPERTIES (\"replication_num\"=\"1\",");
            await Exec(dst,ddl,ct);
            await sink.TestConnectionAsync(doris,ct);
            var d1=DateTime.Today.AddDays(-2);
            var d2=d1.AddDays(1);
            var day=DateOnly.FromDateTime(d1);
            // The first two days immediately outside the seven-day hot window.
            var cold=day.AddDays(-6);
            const string wide="12345678901234567890123456789012345678";
            var expected = new Dictionary<int, Item>();
            string Time(DateTime ts)=>ts.ToString("yyyy-MM-dd HH:mm:ss.ffffff");
            string Timestamp(DateTime ts)=> isOracle ? $"TO_TIMESTAMP('{Time(ts)}','YYYY-MM-DD HH24:MI:SS.FF6')" : $"'{Time(ts)}'";
            string Literal(string? val)=>val is null?"NULL":"'"+val.Replace("'","''")+"'";
            async Task Add(Item row)
            {
                await Exec(src,$"INSERT INTO {source} (ID,CREATED,QTY,NOTE,WIDE_NUMBER,UPDATED) VALUES ({row.Id},{Timestamp(row.Created)},{row.Qty},{Literal(row.Note)},{row.Wide},{Timestamp(row.Updated)})",ct);
                expected.Add(row.Id,row);
            }
            async Task Remove(int id)
            {
                await Exec(src,$"DELETE FROM {source} WHERE ID={id}",ct);
                expected.Remove(id);
            }
            async Task Update(int id,decimal qty,string note,DateTime? updated=null)
            {
                await Exec(src,$"UPDATE {source} SET QTY={qty},NOTE={Literal(note)}"+(updated.HasValue?",UPDATED="+Timestamp(updated.Value):"")+$" WHERE ID={id}",ct);
                expected[id]=expected[id] with { Qty=qty, Note=note, Updated=updated??expected[id].Updated };
            }
            async Task Commit() => await Exec(src,"COMMIT",ct);
            async Task<SyncRunReport> Run(SyncMode mode)
            {
                var result=await engine.RunTableSyncAsync(config,table,mode,ct);
                Trace("sync report",result);
                Require(result.Succeeded,"sync failed: "+result.ErrorMessage);
                return result;
            }
            async Task<InspectionReport> Inspect(bool heal)
            {
                var result=await engine.RunInspectionAsync(config,table,heal,ct);
                Trace(heal?"repair report":"inspection report",result);
                Require(result.Succeeded,"inspection failed: "+result.ErrorMessage);
                return result;
            }
            async Task Verify(bool checkSource = true)
            {
                var actual = new Dictionary<int,Item>();
                await using (var cmd = new MySqlCommand($"SELECT ID, CREATED, QTY, NOTE, CAST(WIDE_NUMBER AS STRING), UPDATED FROM {target}.{table.TargetTable} ORDER BY ID, CREATED", dst))
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    while(await reader.ReadAsync(ct))
                    {
                        int id=checked((int)reader.GetInt64(0));
                        var row=new Item(id,reader.GetDateTime(1),reader.GetDecimal(2),reader.IsDBNull(3)?null:reader.GetString(3),reader.GetString(4),reader.GetDateTime(5));
                        Require(actual.TryAdd(id,row),"old-day ghost or duplicate ID " + id);
                    }
                }
                Trace("target full-key comparison",actual.Values);
                Require(actual.Count==expected.Count,"row count mismatch");
                foreach(var (id,item) in expected)
                    Require(actual.TryGetValue(id,out var got)&&got==item,"key/value mismatch at "+id+" expected "+item+" actual "+got);
                if(!checkSource)return;
                var current=table with { ResolvedSchema=schema };
                var from=isCold?cold:day;
                var sourceFp=await adapter.ComputePartitionFingerprintsAsync(srcCfg,current,from,day.AddDays(1),ct);
                var targetFp=await sink.ComputePartitionFingerprintsAsync(doris,current,from,day.AddDays(1),ct);
                Trace("source fingerprints",sourceFp);
                Trace("target fingerprints",targetFp);
                Require(sourceFp.SequenceEqual(targetFp),"different source/target fingerprints");
                Trace("PASS "+current.Name+" rows, complete composite keys, dates, exact QTY/38 digits, nullable Chinese values, microseconds, hashes");
            }
            async Task<DateTime> SourceClock()
            {
                var clock=await ((ISourceBoundary)adapter).CaptureBoundaryAsync(srcCfg,
                    table with { IncrementalStrategy=IncrementalStrategy.UpdateTime },ct);
                return clock.LastUpdateTime!.Value.DateTime;
            }

            async Task VerifyFullIncrementalWindow()
            {
                Step("zero lookback: update a fetched row after preparation and before full commit");
                var lower=await SourceClock();
                // Deliberately give a different row an update timestamp later than
                // the concurrent change. MAX(UPDATED) would permanently skip ID=1.
                var sentinel=lower.AddMinutes(30);
                await Update(3,18m,"后读行的较晚时间",sentinel);
                await Commit();
                var original=expected[1];
                var before=TablePlan.Create(config,table).Identity;
                var hook=new PreparedHook(async ()=>
                {
                    // Oracle SYSDATE is second resolution. Force distinct timestamps.
                    await Task.Delay(1200,ct);
                    var stamp=await SourceClock();
                    Require(stamp<sentinel,"concurrent update must be strictly earlier than MAX(UPDATED)");
                    await Update(1,91.52m,"全量期间并发改数",stamp);
                    await Commit();
                    Trace("source change committed while full batch prepared",new{stamp,sentinel});
                });
                engine=new SyncEngineService([adapter],sink,store,progress:hook);
                var full=await Run(SyncMode.Full);
                Require(full.RowsRead==3 && full.RowsLoaded==3 && hook.Fired,"full load did not cross prepared barrier");
                var updated=expected[1];
                var mark=await store.GetCheckpointAsync(before,ct);
                var initial=mark?.LastUpdateTime?.DateTime;
                Trace("post-full boundary",new{lower,initial,concurrent=updated.Updated,maxObserved=sentinel,table.LookbackSeconds});
                Require(initial>=lower && initial<updated.Updated && updated.Updated<sentinel,"full checkpoint is outside the safe capture window");
                expected[1]=original;
                await Verify(checkSource:false);
                expected[1]=updated;

                Step("reopen state and replay from pre-full source time");
                store=new SqliteStateStore(dbPath);
                engine=new SyncEngineService([adapter],sink,store);
                var replay=await Run(SyncMode.Incremental);
                Require(replay.RowsRead==2 && replay.RowsLoaded==2,"zero-lookback replay missed the concurrent update or read unrelated historical data");
                await Verify();
                var final=await store.GetCheckpointAsync(before,ct);
                Require(final?.LastUpdateTime?.DateTime==sentinel,"incremental watermark did not advance to the observed maximum");
                Trace("PASS zero-lookback window: old value in full, corrected value after replay",new{old=original.Qty,newValue=updated.Qty,final=final?.LastUpdateTime});
            }

            async Task VerifyPurge()
            {
                Require(logOwned && srcOwned && isOracle && isPurge && table.DedicatedOracleMlog &&
                    table.PurgeOracleMlogAfterSync && table.OracleMlogTable=="MLOG$_"+source,
                    "refusing purge outside the isolated dedicated log");
                var identity=TablePlan.Create(config,table).Identity;
                var anchor=table.InitialSequence!.Value;
                async Task AssertLog(long sequence,params long[] remaining)
                {
                    await using var cmd=src.CreateCommand();
                    cmd.CommandText=$"SELECT SEQUENCE$$ FROM {table.OracleMlogTable} ORDER BY SEQUENCE$$";
                    var actual=new List<long>();
                    await using(var reader=await cmd.ExecuteReaderAsync(ct))
                    {
                        while(await reader.ReadAsync(ct))actual.Add(reader.GetInt64(0));
                    }
                    var mark=await store.GetCheckpointAsync(identity,ct);
                    var pending=await store.GetPendingAsync(identity,ct);
                    Trace("committed range, retained log, pending acknowledgements",new{checkpoint=mark?.LastSequence,actual,pending=pending.Count});
                    Require(mark?.LastSequence==sequence && actual.SequenceEqual(remaining) && pending.Count==0,
                        "purge touched records outside the confirmed interval or left an unresolved acknowledgement");
                }
                Step("dedicated log: full establishes an anchor with an older retained event");
                await Run(SyncMode.Full);
                await AssertLog(anchor,anchor,anchor+1,anchor+2);
                await Verify();
                Step("first bounded increment must retain earlier and later logs");
                var first=await Run(SyncMode.Incremental);
                Require(first.RowsRead==1 && first.RowsLoaded==1,"first bounded batch expected one event");
                await AssertLog(anchor+1,anchor,anchor+2);
                Step("reopen state and consume the remaining upper event");
                store=new SqliteStateStore(dbPath);
                engine=new SyncEngineService([adapter],sink,store);
                var second=await Run(SyncMode.Incremental);
                Require(second.RowsRead==1 && second.RowsLoaded==1,"second bounded batch expected one event");
                await AssertLog(anchor+2,anchor);
                Step("zero-input retry must leave the lower event untouched");
                var empty=await Run(SyncMode.Incremental);
                Require(empty.RowsRead==0 && empty.BatchesSent==0 && empty.RowsLoaded==0,"expected an empty increment");
                await AssertLog(anchor+2,anchor);
                await Verify();
                Trace("PASS exclusive purge deleted only confirmed ranges; retained lower anchor survived empty round");
            }
            Step("seed rows");
            await Add(new(1,d1,50.40m,"中文|A",wide,d1.AddMinutes(1).AddTicks(10)));
            await Add(new(2,d1,-0.28m,null,"-1",d1.AddHours(2).AddTicks(20)));
            await Add(new(3,d2,18.00m,"保留",wide,d2.AddSeconds(10)));
            if(isCold)
            {
                await Add(new(5,d1.AddDays(-6),81.00m,"冷数据原值",wide,d1.AddDays(-6)));
                await Add(new(6,d1.AddDays(-5),32.50m,"冷数据待删除",wide,d1.AddDays(-5)));
            }
            await Commit();
            if(isLog)
            {
                // The QA user may have other logs. Anchor to the three committed
                // inserts on this brand-new table, never to an arbitrary database-wide maximum.
                await using var first=src.CreateCommand();
                first.CommandText=$"SELECT MIN(SEQUENCE$$), MAX(SEQUENCE$$), COUNT(*) FROM {table.OracleMlogTable}";
                await using var reader=await first.ExecuteReaderAsync(ct);
                Require(await reader.ReadAsync(ct)&&!reader.IsDBNull(0),"no initial MLOG sequence");
                var start=reader.GetInt64(0);
                var end=reader.GetInt64(1);
                var count=reader.GetInt64(2);
                Require(start>0 && count==3 && end-start+1==count,"initial log has an unexpected gap; pause concurrent QA writes, then retry");
                table=table with { InitialSequence=isPurge?start:start-1 };
                config=config with { Tables=[table] };
                Trace("verified sequence window",new{first=start,last=end,count,initial=table.InitialSequence});
            }
            if(isWindow)
            {
                await VerifyFullIncrementalWindow();
                Trace("PASS scenario "+scenario);
                continue;
            }
            if(isPurge)
            {
                await VerifyPurge();
                Trace("PASS scenario "+scenario);
                continue;
            }
#if CURRENT
            if(scenario.EndsWith("-transform", StringComparison.Ordinal))
            {
                Step("mapped and renamed values, predicate exit and independently verified replacement");
                TransformSpec Spec(string op, object options) => new("lethewake." + op, JsonSerializer.SerializeToElement(options));
                table = table with
                {
                    TargetTable = "ods_selected",
                    Transforms =
                    [
                        Spec("rename",new { column = "QTY", to = "AMOUNT" }),
                        Spec("convert",new { column = "AMOUNT", type = "Decimal", precision = 20, scale = 2 }),
                        Spec("map",new { column = "NOTE", values = new Dictionary<string,string> { ["中文|A"] = "已选中" } }),
                        Spec("filter",new { column = "NOTE", equals = "已选中" })
                    ]
                };
                config = config with { Tables = [table] };
                using var registry = ConnectorRegistry.Create([adapter], sink);
                var mappedDdl = PlanCompiler.Ddl(config,table,schema,registry)
                    .Replace("PROPERTIES (","PROPERTIES (\"replication_num\"=\"1\",");
                await Exec(dst, mappedDdl, ct);
                async Task Selected(int? id)
                {
                    await using var cmd = new MySqlCommand($"SELECT ID,CREATED,AMOUNT,NOTE,CAST(WIDE_NUMBER AS STRING),UPDATED FROM {target}.{table.TargetTable}",dst);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (id is null)
                    {
                        Require(!await r.ReadAsync(ct),"filtered day still contains visible rows");
                        return;
                    }
                    var value = expected[id.Value];
                    Require(await r.ReadAsync(ct) && r.GetInt64(0)==value.Id && r.GetDateTime(1)==value.Created &&
                        r.GetDecimal(2)==value.Qty && r.GetString(3)=="已选中" && r.GetString(4)==value.Wide &&
                        r.GetDateTime(5)==value.Updated && !await r.ReadAsync(ct),"selected row or key mismatch");
                }
                var preview = await engine.PreviewTableAsync(config,table,10,ct);
                Require(preview.Columns[2]=="AMOUNT" && preview.Rows.Count==1 &&
                    (string?)preview.Rows[0].RawValues[3]=="已选中","preview semantics differ");
                var full = await Run(SyncMode.Full);
                Require(full.RowsRead==3 && full.RowsSkippedByTransform==2 && full.RowsEmitted==1 &&
                    full.RowsVerified==1,"incorrect filtered full counters");
                await Selected(1);
                Require((await Inspect(false)).Mismatches.Count==0,"independent transformed expectation differs");
                var stamp = (await SourceClock()).AddSeconds(2);
                await Update(1,5.01m,"已关闭",stamp);
                await Update(2,18.09m,"中文|A",stamp);
                await Commit();
                var increment = await Run(SyncMode.Incremental);
                Require(increment.RowsRead==2 && increment.RowsVerified==2 && increment.RowsSkippedByTransform==0,
                    "a previously selected key did not produce a tombstone");
                await Selected(2);
                await Update(2,777.01m,"中文|A");
                await Commit();
                Require((await Inspect(false)).Mismatches.Select(x=>x.PartitionDay).SequenceEqual([day]),
                    "did not detect same count different transformed value");
                Require((await Inspect(true)).HealedPartitions.SequenceEqual([day]),"transformed swap failed");
                await Selected(2);
                await Update(2,777.01m,"已关闭");
                await Commit();
                Require((await Inspect(true)).HealedPartitions.SequenceEqual([day]),"filtered empty swap failed");
                await Selected(null);
                Require((await Inspect(false)).Mismatches.Count==0,"empty transformed partition not verified");
                Trace("PASS scenario "+scenario);
                continue;
            }
#endif
            Step(isLog?"log initialization from verified sequence":"full load");
            await Run(isLog?SyncMode.Incremental:SyncMode.Full);
            await Verify();
            if (isGap)
            {
                Step("an earlier uncommitted transaction blocks a later visible log entry");
                var identity = TablePlan.Create(config,table).Identity;
                var checkpoint = await store.GetCheckpointAsync(identity,ct);
                await using var other = new OracleConnection(raw);
                await other.OpenAsync(ct);
                async Task RefuseGap()
                {
                    var result = await engine.RunTableSyncAsync(config,table,SyncMode.Incremental,ct);
                    Trace("protected gap",result);
                    Require(!result.Succeeded && result.BatchesSent==0 && result.ErrorMessage?.Contains("mlog_sequence_gap")==true,
                        "unexpected gap handling");
                    Require(await store.GetCheckpointAsync(identity,ct)==checkpoint,"advanced past an unverified transaction");
                }
                async Task OpenEarlier(int id, bool commit)
                {
                    await using var tx = await other.BeginTransactionAsync(ct);
                    await using var cmd = other.CreateCommand();
                    cmd.Transaction = (OracleTransaction)tx;
                    cmd.CommandText = $"INSERT INTO {source} VALUES ({id},{Timestamp(d1)},2,'held',47,{Timestamp(d1)})";
                    await cmd.ExecuteNonQueryAsync(ct);
                    await Add(new(id+1,d1,5m,"committed","31",d1));
                    await Commit();
                    await RefuseGap();
                    if (commit)
                    {
                        await tx.CommitAsync(ct);
                        expected.Add(id,new(id,d1,2m,"held","47",d1));
                    }
                    else await tx.RollbackAsync(ct);
                }
                await OpenEarlier(4,true);
                Require((await Run(SyncMode.Incremental)).RowsLoaded==2,"missing committed prefix");
                await Verify();
                checkpoint = await store.GetCheckpointAsync(identity,ct);
                await OpenEarlier(6,false);
                await RefuseGap();
                Trace("PASS scenario "+scenario);
                continue;
            }
            var sourceTime=(await ((ISourceBoundary)adapter).CaptureBoundaryAsync(srcCfg,table with{IncrementalStrategy=IncrementalStrategy.UpdateTime},ct)).LastUpdateTime!.Value.DateTime;
            sourceTime=new DateTime(sourceTime.Ticks-sourceTime.Ticks%TimeSpan.TicksPerSecond).AddTicks(1234560);
            Step("time incremental update + insert");
            await Update(1,71.42m,"增量|更新",sourceTime);
            await Add(new(4,d2.AddMinutes(1),12.13m,"补充","0",sourceTime));
            await Commit();
            await Run(SyncMode.Incremental);
            await Verify();
            if(isCold)
            {
                Step("manual historical edit + physical delete outside hot window");
                await Update(5,95.75m,"冷数据|改值");
                await Remove(6);
                await Commit();
                var hot=await Inspect(false);
                Require(hot.FromDay>cold.AddDays(1) && hot.Mismatches.Count==0, "hot inspection should stay clean");
                var resolved=table with {ResolvedSchema=schema};
                var previous=await sink.ComputePartitionFingerprintsAsync(doris,resolved,cold,cold.AddDays(1),ct);
                var expectedCold=await adapter.ComputePartitionFingerprintsAsync(srcCfg,resolved,cold,cold.AddDays(1),ct);
                Require(PartitionDiffer.Diff(expectedCold,previous,0).Count==2,"expected exactly two cold differences");
                config=config with {Inspection=config.Inspection with {ColdStartDay=cold,ColdDaysPerRun=1}};
                var identity=TablePlan.Create(config,table).Identity;
                for(int offset=0;offset<3;offset++)
                {
                    // Reopen SQLite and create a new engine on every pass. The third
                    // pass must wrap to the first day without a duplicate repair.
                    store=new SqliteStateStore(config.StateDbPath);
                    engine=new SyncEngineService([adapter],sink,store);
                    var visited=cold.AddDays(offset%2);
                    Step($"cold scan {offset+1} expected {visited:yyyy-MM-dd}");
                    var result=await Inspect(true);
                    Require(result.Mismatches.Count==0 && result.FromDay==hot.FromDay,"hot range unexpectedly changed");
                    var cursor=await store.GetColdCursorAsync(identity,ct);
                    var reports=await store.GetRecentInspectionReportsAsync(table.Name,2,ct);
                    var coldReport=reports.Single(x=>x.FromDay==visited && x.ToDay==visited);
                    Trace("cold checkpoint and report",new{cursor,coldReport});
                    Require(cursor==cold.AddDays((offset+1)%2),"cold cursor was not persisted");
                    if(offset<2)
                    {
                        Require(coldReport.Succeeded && coldReport.HealedPartitions.SequenceEqual([visited])
                            && coldReport.VerifiedPartitions?.SequenceEqual([visited])==true,
                            "cold range was not independently verified");
                    }
                    else
                    {
                        Require(coldReport.Mismatches.Count==0 && coldReport.HealedPartitions.Count==0,"repeat repair after wrap");
                    }
                    if(offset==0)
                    {
                        var partial=await sink.ComputePartitionFingerprintsAsync(doris,resolved,cold,cold.AddDays(1),ct);
                        Require(partial.Single(x=>x.PartitionDay==cold.AddDays(1))==previous.Single(x=>x.PartitionDay==cold.AddDays(1)),
                            "first pass touched a future partition");
                    }
                }
                await Verify();
                Trace("PASS cold cursor persisted, wrapped and healed exactly one day per pass");
            }
            else if(isLog)
            {
                Step("physical deletes + cross-day reinsertion of same ID");
                await Remove(2);
                await Remove(1);
                await Add(new(1,d2.AddMinutes(3),-89.75m,"重插|跨天",wide,sourceTime));
                await Commit();
                await Run(SyncMode.Incremental);
                await Verify();
                await Run(SyncMode.Incremental);
                await Verify();
                await using var cmd=src.CreateCommand();
                cmd.CommandText=$"SELECT COUNT(*) FROM {table.OracleMlogTable}";
                var count=Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
                Require(count>0,"source log not preserved");
                Trace("PASS empty next round + preserved log",count);
            }
            else
            {
                Step("manual change without UPDATED and physical delete");
                await Update(2,11.07m,"手工改数");
                await Remove(3);
                await Commit();
                var inspection=await Inspect(false);
                var mismatch=inspection.Mismatches.Select(x=>x.PartitionDay).ToHashSet();
                Require(mismatch.SetEquals([day,day.AddDays(1)]),"read-only inspection missed a day");
                Step("heal both partitions then re-inspect");
                var healed=await Inspect(true);
                Require(healed.HealedPartitions.ToHashSet().SetEquals(mismatch),"repair missed a day");
                var post=await Inspect(false);
                Require(post.Mismatches.Count==0,"postcheck mismatch");
                await Verify();
                Step("confirmed empty partition");
                await Remove(1);
                await Remove(2);
                await Commit();
                var emptied=await Inspect(true);
                Require(emptied.HealedPartitions.Contains(day),"empty-day replacement did not happen");
                await Verify();
                Require((await Inspect(false)).Mismatches.Count==0,"empty-day postcheck mismatch");
            }
        }
        finally
        {
            // Only objects created successfully by this invocation are eligible for cleanup.
            var cleanup=new List<string>();
            async Task Drop(DbConnection c,string sql)
            {
                try { await Exec(c,sql,CancellationToken.None); Trace("CLEAN "+sql); }
                catch(Exception ex) { cleanup.Add(sql+": "+ex.Message); }
            }
            if(logOwned)await Drop(src,$"DROP MATERIALIZED VIEW LOG ON {source}");
            if(srcOwned)await Drop(src,$"DROP TABLE {source}"+(isOracle?" PURGE":""));
            if(targetOwned)await Drop(dst,$"DROP DATABASE {target}");
            if(cleanup.Count>0)
            {
                Trace("cleanup failures",cleanup);
                failures.Add("cleanup:"+scenario);
            }
        }
        Trace("PASS scenario "+scenario);
    }
    catch (Exception ex)
    {
        failures.Add(scenario);
        Trace("FAIL "+current, new{error=ex.GetType().Name,message=ex.Message,stack=ex.StackTrace,retry=runCommand+scenario});
    }
}
Console.WriteLine($"Completed {cases.Length} scenario(s); failures={string.Join(',',failures)}");
return failures.Count==0?0:1;

internal sealed record Item(int Id, DateTime Created, decimal Qty, string? Note, string Wide, DateTime Updated);

internal sealed class PreparedHook(Func<Task> write) : IProgressSink
{
    private int _fired;
    public bool Fired => Volatile.Read(ref _fired)!=0;

    public void Report(string table,string stage,long rows)
    {
        // Wait until every original value is in a reader buffer. The writer cannot
        // dispatch this batch until the callback completes on its separate connection.
        if(stage=="prepared" && rows>=3 && Interlocked.CompareExchange(ref _fired,1,0)==0)
            write().GetAwaiter().GetResult();
    }
}
