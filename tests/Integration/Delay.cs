using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Sink.Doris;
using MySqlConnector;

const string endpoint="http://127.0.0.1:28040";
var db="lw_delay_"+Guid.NewGuid().ToString("N");
const string table="two_phase";
var sink=new DorisSinkConfig{Database=db, QueryHost="127.0.0.1",QueryPort=29030,
    FeHttpEndpoints="http://127.0.0.1:28030",BeHttpEndpoints=endpoint, DirectToBe=true,
    MaxRetries=0,HttpTimeoutSeconds=10,Username="root"};
var model=new TableSyncConfig{Name=table,TargetTable=table,SourceTable=table,Columns=["ID","QTY"],PrimaryKeys=["ID"]};
using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(75));
var ct=timeout.Token;
using var http=new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false }){Timeout=TimeSpan.FromSeconds(15)};
using var client=new DorisStreamLoadSink(http);
await using var conn=new MySqlConnection(new MySqlConnectionStringBuilder{Server=sink.QueryHost,Port=29030,
    UserID=sink.Username, ConnectionTimeout=5,Pooling=false}.ConnectionString);
await conn.OpenAsync(ct);
var clock=Stopwatch.StartNew();
void Print(string title,object? obj=null)=>Console.WriteLine($"{clock.Elapsed.TotalMilliseconds:F1}ms {title} {JsonSerializer.Serialize(obj)}");
void Require(bool condition,string msg){if(!condition)throw new InvalidOperationException(msg);}
async Task Exec(string q)
{
    await using var cmd=new MySqlCommand(q,conn){CommandTimeout=10};
    await cmd.ExecuteNonQueryAsync(CancellationToken.None);
}
async Task<long> Count()
{
    await using var cmd=new MySqlCommand($"SELECT COUNT(*) FROM {db}.{table}",conn){CommandTimeout=10};
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
}
async Task<JsonElement> Put(string label,byte[] payload,string? operation=null,long? txn=null)
{
    using var req=new HttpRequestMessage(HttpMethod.Put,$"{endpoint}/api/{db}/{table}/_stream_load"+(operation is null?"":"_2pc"));
    req.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(sink.Username+":")));
    if(operation is null)
    {
        req.Headers.TryAddWithoutValidation("label",label);
        req.Headers.TryAddWithoutValidation("format","csv");
        req.Headers.TryAddWithoutValidation("two_phase_commit","true");
        req.Headers.TryAddWithoutValidation("column_separator","\\x01");
        req.Headers.TryAddWithoutValidation("line_delimiter","\\x02");
        req.Headers.TryAddWithoutValidation("columns","ID,QTY,_lw_delete_flag");
        req.Headers.TryAddWithoutValidation("merge_type","MERGE");
        req.Headers.TryAddWithoutValidation("delete","_lw_delete_flag=1");
        req.Headers.TryAddWithoutValidation("strict_mode","true");
        req.Headers.TryAddWithoutValidation("max_filter_ratio","0");
    }
    else
    {
        req.Headers.TryAddWithoutValidation("txn_id",txn!.Value.ToString());
        req.Headers.TryAddWithoutValidation("txn_operation",operation);
    }
    req.Content=new ByteArrayContent(payload);
    // BE can close the preceding duplicate-label upload without consuming its body.
    // Each explicit 2PC command uses its own connection.
    using var commandHttp=new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false }){Timeout=TimeSpan.FromSeconds(15)};
    using var resp=await commandHttp.SendAsync(req,operation=="abort"?CancellationToken.None:ct);
    resp.EnsureSuccessStatusCode();
    var body=await resp.Content.ReadAsStringAsync();
    return JsonSerializer.Deserialize<JsonElement>(body);
}
Print("test",new{db,table,driver=typeof(DorisStreamLoadSink).Assembly.ManifestModule.ModuleVersionId});
await Exec($"CREATE DATABASE {db}");
try
{
    await Exec($"CREATE TABLE {db}.{table} (ID BIGINT NOT NULL,QTY INT NOT NULL) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 2 PROPERTIES (\"replication_num\"=\"1\",\"enable_unique_key_merge_on_write\"=\"true\")");
    bool committed=false, publishTimeout=false;
    for(var round=1;round<=4;round++)
    {
        var label="lw_2pc_"+Guid.NewGuid().ToString("N");
        using var encoder=new DorisRowEncoder();
        encoder.AppendRow(new RowRecord([round,11*round]));
        var payload=encoder.DetachRawCopy();
        var prep=await Put(label,payload);
        Print("upload",prep);
        Require(prep.GetProperty("Status").GetString()=="Success"&&prep.GetProperty("NumberLoadedRows").GetInt64()==1,"prepare not accepted");
        long? txn=prep.GetProperty("TxnId").GetInt64();
        try
        {
            var pre=await client.QueryLoadAsync(sink,label,ct);
            var before=await Count();
            Print("state before commit",new{round,pre.Status,state=pre.State.ToString(),before});
            Require(pre.State==LoadState.Pending&&pre.Status.StartsWith("PRE",StringComparison.OrdinalIgnoreCase)&&before==round-1,"prepared batch prematurely visible");
            if(round==1)
            {
                var dup=await client.WriteStreamLoadAsync(sink,model,payload,label,CompressionKind.None,null,ct);
                var count=await Count();
                Print("duplicate before commit",new{dup.Status,dup.ExistingJobStatus,state=dup.State.ToString(),count});
                Require(dup.State!=LoadState.Visible&&count==0,"duplicate marked as visible");
                await Task.Delay(350,ct);
                var delayed=await client.QueryLoadAsync(sink,label,ct);
                Require(delayed.State==LoadState.Pending&&await Count()==0,"unexpected publication before commit");
                Print("delayed state",new{delayed.Status,state=delayed.State.ToString()});
            }
            var commit=Put(label,[],"commit",txn);
            var watch=Stopwatch.StartNew();
            string? prior=null;
            int polls=0;
            bool visible=false;
            while(watch.Elapsed.TotalSeconds<10)
            {
                if(commit.IsFaulted)await commit;
                var observed=await client.QueryLoadAsync(sink,label,ct);
                if(prior!=observed.Status)Print("state while committing",new{observed.Status,state=observed.State.ToString(),polls});
                prior=observed.Status;
                polls++;
                if(observed.Status=="COMMITTED")
                {
                    committed=true;
                    Require(observed.State==LoadState.Committed,"premature COMMITTED classification");
                }
                if(observed.State==LoadState.Visible){visible=true;break;}
                if(polls>=18)await Task.Delay(10,ct);
            }
            var response=await commit;
            Print("commit reply",response);
            txn=null;
            publishTimeout|=response.ToString().Contains("Publish Timeout",StringComparison.OrdinalIgnoreCase);
            var after=await Count();
            Print("after commit",new{round,visible,polls,after});
            Require(visible&&after==round,"visible count differs from committed rows");
            if(committed)break;
        }
        finally
        {
            if(txn is not null) Print("cleanup prepared transaction",await Put(label,[],"abort",txn));
        }
    }
    Print("PASS",new{committedObserved=committed,publishTimeoutObserved=publishTimeout});
}
finally
{
    await Exec($"DROP DATABASE {db}");
    Print("cleaned isolated database",db);
}
