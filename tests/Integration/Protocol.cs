using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using MySqlConnector;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var ct = deadline.Token;
using var adapter = new DorisStreamLoadSink();
var db = $"lw_protocol_{Guid.NewGuid():N}";
var sink = new DorisSinkConfig {
    Database=db, QueryHost="127.0.0.1", QueryPort=29030, FeHttpEndpoints="http://127.0.0.1:28030",
    DirectToBe=true, BeHttpEndpoints="http://127.0.0.1:28040", Username="root", HttpTimeoutSeconds=30, MaxRetries=2,
    ReadStreamLoadHistory=true
};
var schema = new TableSchema(null,"orders",[
    new("ID",CanonicalType.Int64,"BIGINT", false, IsPrimaryKey:true),
    new("CREATED",CanonicalType.DateTime,"DATETIME",false),
    new("STATUS",CanonicalType.String,"VARCHAR",true,MaxLength:64),
    new("QTY",CanonicalType.Decimal,"DECIMAL",true,18,4)
], "test");
var table = new TableSyncConfig { Name="orders",TargetTable="orders", SourceTable="orders", Columns=["ID","CREATED","STATUS","QTY"],
    PrimaryKeys=["ID"], PartitionColumn="CREATED", ChecksumColumns=["ID","CREATED","STATUS","QTY"],ChecksumNumericColumn="QTY",ResolvedSchema=schema };
var d = new DateOnly(2026,12,11);
var d1 = d.ToDateTime(TimeOnly.MinValue).AddMilliseconds(100);
var d2 = d1.AddDays(1);
var connstr= new MySqlConnectionStringBuilder { Server=sink.QueryHost, Port=(uint)sink.QueryPort, UserID=sink.Username, ConnectionTimeout=5, Pooling=false }.ConnectionString;
await using var conn = new MySqlConnection(connstr);
await conn.OpenAsync(ct);
async Task Exec(string query)
{
    await using var cmd=new MySqlCommand(query,conn);
    await cmd.ExecuteNonQueryAsync(ct);
}
async Task PrintRows(string query)
{
    await using var cmd=new MySqlCommand(query,conn);
    await using var reader=await cmd.ExecuteReaderAsync(ct);
    Console.WriteLine(string.Join(' ',Enumerable.Range(0,reader.FieldCount).Select(i=>reader.GetName(i))));
    while(await reader.ReadAsync(ct))
        Console.WriteLine(string.Join(' ',Enumerable.Range(0,reader.FieldCount).Select(i=>reader.GetValue(i))));
}
void Print(string label, object? obj)=>Console.WriteLine(label+" "+JsonSerializer.Serialize(obj));
async Task<StreamLoadResult> Put(string label,RowRecord[] rows,string? temp=null,CompressionKind kind=CompressionKind.Zstd)
{
    using var encoder = new DorisRowEncoder();
    foreach(var row in rows)encoder.AppendRow(row);
    var result=await adapter.WriteStreamLoadAsync(sink, table,encoder.BuildPayload(kind),label,kind,temp,ct);
    Print(label,result);
    return result;
}
void Assert(bool ok, string what)
{
    if (!ok) throw new Exception(what);
    Console.WriteLine("PASS "+what);
}
Console.WriteLine("Testing "+db);
await Exec("CREATE DATABASE "+db);
try
{
    await adapter.TestConnectionAsync(sink,ct);
    var sql=DorisSqlWriter.WriteCreateTableDdl(db,table,schema).Replace("PROPERTIES (","PROPERTIES (\"replication_num\"=\"1\",");
    await Exec(sql);
    RowRecord[] initial=[new([5L,d1,"生产",8.5001m]),new([5L,d2,"同号",6m]),new([6L,d1,"订单",9m])];
    var load=await Put("first",initial);
    Assert(load.State==LoadState.Visible&&load.LoadedRows==3&&load.FilteredRows==0,"initial three keyed rows");
    var recheck=await adapter.QueryLoadAsync(sink,"first",ct);
    Print("GET",recheck);
    Assert(recheck.State==LoadState.Visible,"get_load_state visible");
    var duplicate=await Put("first",initial);
    // QueryLoadAsync normalizes the visible status. The existing-job field carries
    // Doris's duplicate acknowledgement and missing counts must remain unknown.
    Assert(duplicate.ExistingJobStatus=="FINISHED" && duplicate.State==LoadState.Visible &&
        (duplicate.LoadedRows is null || duplicate.LoadedRows==3),"duplicate label resolves against the original visible load");
    var mixed=await Put("mixed",[new([5L,d1,null,null],RowOperation.Delete),new([6L,d1,"更新",7.5m])],kind:CompressionKind.None);
    Assert(mixed.State==LoadState.Visible&&mixed.LoadedRows==2&&mixed.FilteredRows==0,"mixed delete and update");
    var before=await adapter.ComputePartitionFingerprintsAsync(sink,table,d,d.AddDays(1),ct);
    Print("before",before);
    Assert(before.Count==2 && before[0].RowCount==1 && before[0].NumericChecksum==7.5m&&before[1].RowCount==1&&before[1].NumericChecksum==6m,"same ID on other day retained");
    var tmp=await adapter.CreateTemporaryPartitionAsync(sink,table,d,ct);
    Assert(await adapter.TemporaryPartitionExistsAsync(sink,table,tmp,ct)==true,"temporary partition exists");
    var staged=await Put("staged",[new([7L,d1,"临时分区",99.55m])],tmp);
    Assert(staged.State==LoadState.Visible&&staged.LoadedRows==1,"temporary stream load");
    var stagedRead=await adapter.ComputeTemporaryFingerprintsAsync(sink,table,d,tmp,ct);
    Print("staged",stagedRead);
    Assert(stagedRead.Single().NumericChecksum==99.55m,"temporary SELECT independent of formal");
    await adapter.ReplacePartitionWithTemporaryAsync(sink,table,d,tmp,ct);
    Assert(await adapter.TemporaryPartitionExistsAsync(sink,table,tmp,ct)==false,"temporary partition consumed");
    var after=await adapter.ComputePartitionFingerprintsAsync(sink,table,d,d.AddDays(1),ct);
    Print("after",after);
    Assert(after[0]==stagedRead[0]&&after[1]==before[1],"verified swap and adjoining partition");
    await adapter.DropTemporaryPartitionIfExistsAsync(sink,table,tmp,ct);
    Console.WriteLine("PASS cleanup after swap");
    var wide = new WideTableConfig {Name="mv_orders",Kind=WideTableKind.AsyncMv,DistributedByColumn="ID",
        QuerySql=$"SELECT ID, CREATED, QTY FROM {db}.orders"};
    var ddl=DorisSqlWriter.WriteCreateAsyncMaterializedViewDdl(db,wide).Replace("PROPERTIES (","PROPERTIES (\"replication_num\"=\"1\",");
    Console.WriteLine(ddl);
    await Exec(ddl);
    await Task.Delay(1500,ct);
    await adapter.RefreshMaterializedViewsAsync(sink,[wide.Name],ct);
    await Task.Delay(2000,ct);
    await PrintRows($"SELECT * FROM mv_infos(\"database\"=\"{db}\") WHERE Name='mv_orders'");
    await PrintRows($"SELECT * FROM tasks(\"type\"=\"mv\") WHERE MvName='mv_orders' LIMIT 2");
    await PrintRows($"SHOW STREAM LOAD FROM {db} WHERE LABEL='first'");
    var history=await adapter.QueryLoadAsync(sink,"first",ct);
    Print("GET with history", history);
    var views=await adapter.ListMaterializedViewsAsync(sink,ct);
    Print("views",views);
    Assert(views.Single().Name==wide.Name&&views.Single().LastRefreshState=="SUCCESS","report latest MV refresh");
    var fixtureSchema = new TableSchema(null, "lw_fid_orders", [
        new("ID",CanonicalType.Int64,"BIGINT", false, IsPrimaryKey:true),
        new("CREATED",CanonicalType.DateTime,"DATETIME",false),
        new("QTY",CanonicalType.Decimal,"DECIMAL",true,18,2),
        new("NOTE",CanonicalType.String,"VARCHAR",true,MaxLength:80),
        new("WIDE_NUMBER",CanonicalType.Decimal,"DECIMAL",true,38,0),
        new("UPDATED",CanonicalType.DateTime,"DATETIME",true)
    ], "fixture");
    var names=fixtureSchema.Columns.Select(c=>c.Name).ToList();
    var fixture=table with { Name="fixture",SourceTable="lw_fid_orders",TargetTable="lw_fid_orders", Columns=names, ChecksumColumns=names,ResolvedSchema=fixtureSchema };
    await Exec(DorisSqlWriter.WriteCreateTableDdl(db,fixture,fixtureSchema).Replace("PROPERTIES (","PROPERTIES (\"replication_num\"=\"1\","));
    var day0=new DateTime(2026,12,1);
    using var fixtureEncoder=new DorisRowEncoder();
    fixtureEncoder.AppendRow(new RowRecord([1L,day0,50.40m,"中文|A","12345678901234567890123456789012345678",day0.AddSeconds(100).AddTicks(10)]));
    fixtureEncoder.AppendRow(new RowRecord([2L,day0,-0.28m,null,"-1",day0.AddHours(23).AddSeconds(40).AddTicks(20)]));
    var written=await adapter.WriteStreamLoadAsync(sink,fixture,fixtureEncoder.BuildPayload(CompressionKind.Zstd),"fixture",CompressionKind.Zstd,null,ct);
    Print("fixture",written);
    var day=DateOnly.FromDateTime(day0);
    var fp=await adapter.ComputePartitionFingerprintsAsync(sink,fixture,day,day,ct);
    Print("Doris shared Oracle/MySQL rows",fp);
    if(fp.Single().HashChecksum==3340019376L && fp.Single().RowCount==2 && fp.Single().NumericChecksum==50.12m) Console.WriteLine("PASS identical Oracle / MySQL / Doris fixture");
    else throw new InvalidOperationException("shared_fixture_mismatch");
    if (args.Contains("wait"))
    {
        var watch=System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < 150)
        {
            var recovery=await adapter.QueryLoadAsync(sink,"mixed",ct);
            Console.WriteLine($"Recovery attempt after {watch.Elapsed.TotalSeconds:F1}s: {recovery.State} {recovery.LoadedRows} ({recovery.Message})");
            if (recovery.LoadedRows.HasValue) break;
            await Task.Delay(5000,ct);
        }
        await PrintRows($"SHOW STREAM LOAD FROM {db} WHERE LABEL='mixed'");
        var final=await adapter.QueryLoadAsync(sink,"mixed",ct);
        Print("GET with delayed history", final);
        Assert(final.State==LoadState.Visible&&final.LoadedRows==2&&final.FilteredRows==0&&final.TargetTable=="orders","recover visible row counts using SHOW STREAM LOAD");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL protocol {ex.GetType().Name} {ex.Message}");
    Environment.ExitCode = 1;
}
finally
{
    await Exec("DROP DATABASE "+db);
    Console.WriteLine("Removed "+db);
}
