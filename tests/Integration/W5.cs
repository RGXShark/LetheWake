using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;

using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct = limit.Token;
var oracle = new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_ORA"));
if (oracle.DataSource != "127.0.0.1:21521/FREEPDB1" || oracle.UserID != "LW_QA")
    throw new InvalidOperationException("isolated_endpoint_required");
await using var src = new OracleConnection(oracle.ConnectionString);
await using var dst = new MySqlConnection("Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;");
await src.OpenAsync(ct);
await dst.OpenAsync(ct);
async Task Exec(DbConnection db, string sql)
{
    await using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(ct);
}
var database = IsolatedRun.Database;
await Exec(dst, $"CREATE DATABASE IF NOT EXISTS {database}");
await Exec(dst, $"USE {database}");
await Exec(src, "CREATE TABLE W5_SOURCE (ID NUMBER(15,0) PRIMARY KEY, QTY NUMBER(8,0), TAG VARCHAR2(32), UPDATED DATE)");
await Exec(src, "CREATE MATERIALIZED VIEW LOG ON W5_SOURCE WITH PRIMARY KEY");
await Exec(src, "INSERT INTO W5_SOURCE SELECT LEVEL, MOD(LEVEL,1000), 'item-' || LEVEL, DATE '2026-01-01' FROM DUAL CONNECT BY LEVEL <= 100000");
await Exec(src, "COMMIT");
var table = new TableSyncConfig
{
    Name = "unit", SourceName = "ora", SourceTable = "W5_SOURCE", TargetTable = "original",
    IncrementalStrategy = IncrementalStrategy.OracleMlog, OracleMlogTable = "MLOG$_W5_SOURCE", PrimaryKeys = ["ID"]
};
var config = new LetheWakeConfig
{
    ProjectName = "w5-test", StateDbPath = Path.Combine(IsolatedRun.Evidence, "journal.db"),
    Sources = new() { ["ora"] = new() { Kind = SourceKind.Oracle, ConnectionStringEnv = "LW_QA_ORA" } },
    Doris = new DorisSinkConfig
    {
        Database = database, QueryHost = "127.0.0.1", QueryPort = 29030,
        FeHttpEndpoints = "http://127.0.0.1:28030", DirectToBe = true, BeHttpEndpoints = "http://127.0.0.1:28040",
        Compression = CompressionKind.None
    },
    Tables = [table]
};
// Reproduce the field topology without modifying the shared source log.
await Exec(dst,"CREATE TABLE wj (ID BIGINT NOT NULL,QTY INT, TAG VARCHAR(128), UPDATED DATETIME(6)) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 1 PROPERTIES ('replication_num'='1','enable_unique_key_merge_on_write'='true')");
var standard = table with { Name="wj", TargetTable="wj", IncrementalStrategy=IncrementalStrategy.UpdateTime,
    OracleMlogTable=null, UpdateTimeColumn="UPDATED", Parallelism=4, WriteParallelism=2, BatchRowCount=50000 };
var testConfig = config with { Tables=[standard], StateDbPath=Path.Combine(IsolatedRun.Evidence,"field.db"),
    Doris=config.Doris with { CompressionMode=CompressionSelectionMode.Auto, ReadStreamLoadHistory=false } };
using (var fieldSink = new LetheWake.Sink.Doris.DorisStreamLoadSink())
{
    var engine = new LetheWake.Core.SyncEngineService([new LetheWake.Sources.Oracle.OracleSourceAdapter()],
        fieldSink,new LetheWake.Storage.Sqlite.SqliteStateStore(testConfig.StateDbPath));
    var report = await engine.RunTableSyncAsync(testConfig,standard,SyncMode.Full,ct);
    if (!report.Succeeded || report.RowsLoaded != 100000)
        throw new Exception("field_sync_failed " + report.ErrorMessage);
    using var check = new MySqlCommand("SELECT COUNT(*) FROM wj WHERE QTY=ID%1000",dst);
    if (Convert.ToInt64(await check.ExecuteScalarAsync(ct))!=100000) throw new Exception("field_count");
    Console.WriteLine("PASS WJ 4 readers 2 writers Auto history off, 100000 rows independently verified");
}
await Exec(dst,"CREATE TABLE wj_loss LIKE wj");
var lossTable = standard with { Name="loss", TargetTable="wj_loss" };
var history = args.Contains("--reply-history");
var lossConfig = testConfig with { Tables=[lossTable], StateDbPath=Path.Combine(IsolatedRun.Evidence,"loss.db"),
    Doris=testConfig.Doris with { ReadStreamLoadHistory=history } };
using (var loss = new LoseOneReply())
using (var client = new HttpClient(loss))
using (var lossSink = new LetheWake.Sink.Doris.DorisStreamLoadSink(client))
{
    async Task<SyncRunReport> RunLoss()
    {
        var e = new LetheWake.Core.SyncEngineService([new LetheWake.Sources.Oracle.OracleSourceAdapter()],
            lossSink,new LetheWake.Storage.Sqlite.SqliteStateStore(lossConfig.StateDbPath));
        return await e.RunTableSyncAsync(lossConfig,lossTable,SyncMode.Full,ct);
    }
    var firstRun = await RunLoss();
    if (loss.Lost == null) throw new Exception("expected_lost_response");
    var putsBefore = loss.Sends.Count;
    if (history && !firstRun.Succeeded)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(150))
        {
            using var query = new MySqlCommand($"SHOW STREAM LOAD FROM {database} WHERE LABEL = @label",dst);
            query.Parameters.AddWithValue("@label",loss.Lost);
            using (var rows = await query.ExecuteReaderAsync(ct))
            {
                if (await rows.ReadAsync(ct))
                {
                    Console.WriteLine($"History after {waited.Elapsed}: {rows["Status"]}, rows={rows["LoadedRows"]}, table={rows["Table"]}");
                    break;
                }
            }
            await Task.Delay(3000,ct);
        }
        var proof = await lossSink.QueryLoadAsync(lossConfig.Doris, loss.Lost,ct);
        Console.WriteLine($"Query proof state={proof.State} loaded={proof.LoadedRows} filtered={proof.FilteredRows} message={proof.Message}");
    }
    var afterRestart = firstRun.Succeeded ? firstRun : await RunLoss();
    using var actual = new MySqlCommand("SELECT COUNT(*) FROM wj_loss WHERE QTY=ID%1000",dst);
    var visible = Convert.ToInt64(await actual.ExecuteScalarAsync(ct));
    if (loss.Sends.Count(label => label == loss.Lost) != 1 || (afterRestart.Succeeded && visible != 100000))
        throw new Exception("unsafe_loss_recovery");
    Console.WriteLine($"WJ lost response history={history} first={firstRun.Succeeded} restart={afterRestart.Succeeded} visible={visible} putsBefore={putsBefore} putsAfter={loss.Sends.Count} error={afterRestart.ErrorMessage}");
    if (history && !afterRestart.Succeeded) Environment.ExitCode=1;
}
if (history) return;
var settings = Path.Combine(IsolatedRun.Evidence, "w5.json");
var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };
await File.WriteAllTextAsync(settings, JsonSerializer.Serialize(config, json), ct);
var cli = args[0];
async Task Browser(string phase)
{
    if (args.Length < 2) return;
    var start = new ProcessStartInfo("node")
    {
        WorkingDirectory = IsolatedRun.Evidence, UseShellExecute = false, CreateNoWindow = true,
        ArgumentList = { args[1], phase }
    };
    using var browser = Process.Start(start)!;
    using var cancel = ct.Register(() => { if (!browser.HasExited) browser.Kill(true); });
    await browser.WaitForExitAsync(ct);
    if (browser.ExitCode != 0) throw new InvalidOperationException("browser_failed_" + phase);
}
async Task<ReplicaResult> Step(string op, string current, string? generation = null)
{
    var sw = Stopwatch.StartNew();
    var start = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = IsolatedRun.Evidence, RedirectStandardOutput = true, RedirectStandardError = true,
        UseShellExecute = false, CreateNoWindow = true
    };
    foreach (var arg in new[] { cli, "recovery", "snapshot", op, "--lang", "en-US", "--config", settings,
        "--table", table.Name, "--expected", current, "--confirm" }) start.ArgumentList.Add(arg);
    if (generation is not null)
    {
        start.ArgumentList.Add("--generation");
        start.ArgumentList.Add(generation);
    }
    if (op is "rebuild" or "refresh") start.ArgumentList.Add("--single-replica");
    using var child = Process.Start(start)!;
    using var cancel = ct.Register(() => { if (!child.HasExited) child.Kill(entireProcessTree: true); });
    var output = child.StandardOutput.ReadToEndAsync(ct);
    var error = child.StandardError.ReadToEndAsync(ct);
    await child.WaitForExitAsync(ct);
    if (child.ExitCode != 0)
    {
        Console.WriteLine(await error);
        throw new InvalidOperationException("cli_failed_" + op);
    }
    var result = JsonSerializer.Deserialize<ReplicaResult>(await output, json)!;
    Console.WriteLine(JsonSerializer.Serialize(new { result, elapsedMs = sw.ElapsedMilliseconds }));
    return result;
}
async Task Check(string view, long expected)
{
    await using var cmd = new MySqlCommand($"SELECT SUM(ID) FROM {view}", dst);
    if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) != expected) throw new Exception("unexpected_data");
}

var initial = await Step("rebuild", "none");
var first = initial.Receipt!.Generation;
if (initial.Receipt.Upserts != 100000) throw new Exception("bad_first_load");
await Step("publish", "none", first);
if ((await Step("status", first)).Active != first) throw new Exception("active_generation_missing");
await Check(initial.View, 5000050000L);
await Browser("first");
await Exec(src, "UPDATE W5_SOURCE SET QTY=NULL, TAG='changed' WHERE ID=2");
await Exec(src, "DELETE FROM W5_SOURCE WHERE ID=1");
await Exec(src, "INSERT INTO W5_SOURCE VALUES (100001,1,'late', DATE '2000-01-01')");
await Exec(src, "COMMIT");
var delta = await Step("refresh", first);
if (delta.Receipt is not { Rows: 100000, Deletes: 1, Upserts: 2 }) throw new Exception("delta_not_incremental");
var second = delta.Receipt.Generation;
await Check(initial.View, 5000050000L);
await Step("publish", first, second);
await Check(initial.View, 5000150000L);
var replay = await Step("refresh", second);
if (replay.Receipt is not { Upserts: 0, Deletes: 0, Batches: 0 }) throw new Exception("replay_wrote_rows");
await Step("rollback", second, first);
await Check(initial.View, 5000050000L);
Console.WriteLine("PASS isolated 100k, late insert, update, delete, unchanged replay and rollback");
await Browser("delta");
if (args.Length > 1)
{
    await Exec(src, "DELETE FROM W5_SOURCE");
    await Exec(src, "COMMIT");
    // The ordinary target deliberately retains one row after the source is emptied.
    // The independent replica and full audit must not delete or rewrite it.
    await Exec(dst, "CREATE TABLE original (ID BIGINT NOT NULL, QTY INT, TAG VARCHAR(64), UPDATED DATETIME(6)) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 1 PROPERTIES ('replication_num'='1')");
    await Exec(dst, "INSERT INTO original VALUES(7,1,'private-row','2024-01-01')");
    await Browser("empty");
    await Check("original",7);
}

// Keep the original 100k fixture intact. This independent projection reproduces
// the Oracle TM9 / Doris fixed-scale discrepancy, including a 38th-digit change.
await Exec(src, "CREATE TABLE W5_UNIT_EXT (UNIT_RRN NUMBER(15,0) PRIMARY KEY, LEAK_RATE NUMBER(*,20))");
await Exec(src, """
    INSERT ALL
        INTO W5_UNIT_EXT VALUES (1, 0.5)
        INTO W5_UNIT_EXT VALUES (2, 1)
        INTO W5_UNIT_EXT VALUES (3, 0.12345678901234567891)
        INTO W5_UNIT_EXT VALUES (4, 1.12345678901234567891)
        INTO W5_UNIT_EXT VALUES (5, 0.00000000000000000001)
        INTO W5_UNIT_EXT VALUES (6, NULL)
        INTO W5_UNIT_EXT VALUES (7, 123456789012345678.12345678901234567891)
    SELECT 1 FROM DUAL
    """);
await Exec(src, "COMMIT");
table = table with
{
    Name = "unit_ext", SourceTable = "W5_UNIT_EXT", TargetTable = "original_ext",
    PrimaryKeys = ["UNIT_RRN"], OracleMlogTable = "MLOG$_W5_UNIT_EXT",
    MappingOverrides = [new MappingOverride
    {
        SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)",
        Confirmed = true, Reason = "Synthetic fixed-scale regression"
    }]
};
settings = Path.Combine(IsolatedRun.Evidence, "w5-decimal.json");
await File.WriteAllTextAsync(settings, JsonSerializer.Serialize(config with { Tables = [table] }, json), ct);
var baseline = await Step("rebuild", "none");
if (baseline.Receipt is not { Rows: 7, Upserts: 7 }) throw new Exception("decimal_initial_rows");
var generation = baseline.Receipt.Generation;
await Step("publish", "none", generation);
var unchanged = await Step("refresh", generation);
if (unchanged.Receipt is not { Batches: 0 } || unchanged.Receipt.Digest != baseline.Receipt.Digest)
    throw new Exception("decimal_phantom_change");
await Exec(src, "UPDATE W5_UNIT_EXT SET LEAK_RATE=123456789012345678.12345678901234567892 WHERE UNIT_RRN=7");
await Exec(src, "COMMIT");
var changed = await Step("refresh", generation);
if (changed.Receipt is not { Upserts: 1, Deletes: 0 }) throw new Exception("decimal_change_not_detected");
await Step("publish", generation, changed.Receipt.Generation);
await using var readback = new MySqlCommand(
    $"SELECT CAST(LEAK_RATE AS STRING) FROM {baseline.View} ORDER BY UNIT_RRN", dst);
await using var reader = await readback.ExecuteReaderAsync(ct);
string?[] expected =
[
    "0.50000000000000000000", "1.00000000000000000000", "0.12345678901234567891",
    "1.12345678901234567891", "0.00000000000000000001", null, "123456789012345678.12345678901234567892"
];
foreach (var value in expected)
{
    if (!await reader.ReadAsync(ct) || (reader.IsDBNull(0) ? null : reader.GetString(0)) != value)
        throw new Exception("decimal_readback_mismatch");
}
if (await reader.ReadAsync(ct)) throw new Exception("decimal_unexpected_rows");
Console.WriteLine("PASS NUMBER(*,20) exact readback, unchanged replay and 38th-digit update");
await reader.CloseAsync();

// Reproduce the four wrong-text publications with independent target SQL.
await Exec(src, "CREATE TABLE W6_CODES (ID NUMBER(15,0) PRIMARY KEY, CODE NUMBER, RATE NUMBER(38,38))");
await Exec(src, "INSERT INTO W6_CODES VALUES (1,1,1E-38)");
await Exec(src, "COMMIT");
table = table with
{
    Name = "codes", SourceTable = "W6_CODES", TargetTable = "codes_target", PrimaryKeys = ["ID"],
    OracleMlogTable = "MLOG$_W6_CODES",
    MappingOverrides = [new MappingOverride { SourceColumn = "CODE", TargetType = "VARCHAR(128)",
        Confirmed = true, Reason = "Synthetic code" }]
};
config = config with { Tables = [table] };
using var target = new LetheWake.Sink.Doris.DorisStreamLoadSink();
var replicas = new ReplicaService(new LetheWake.Sources.Oracle.OracleSourceAdapter(),target);
var codes = await replicas.RunAsync(config,table,"rebuild",null,"none",false,ct,true);
var activeId = codes.Receipt!.Generation;
await replicas.RunAsync(config,table,"publish",activeId,"none",false,ct);
foreach (var wrong in new[] { "0001", "1E0", "1.000", " 1 " })
{
    var next = await replicas.RunAsync(config,table,"refresh",null,activeId,false,ct,true);
    var shadow = next.View[..^7] + next.Receipt!.Generation;
    await Exec(dst,$"UPDATE {shadow} SET CODE='{wrong}' WHERE ID=1");
    async Task<string> Code(string name)
    {
        await using var query = new MySqlCommand($"SELECT CODE FROM {name} WHERE ID=1",dst);
        return (string)(await query.ExecuteScalarAsync(ct))!;
    }
    if (await Code(shadow) != wrong) throw new Exception("mutation_not_observed");
    try
    {
        await replicas.RunAsync(config,table,"publish",next.Receipt.Generation,activeId,false,ct);
        throw new Exception("wrong_text_published");
    }
    catch (InvalidOperationException error) when (error.Message == "snapshot_check_failed") { }
    if (await Code(codes.View) != "1" || (await replicas.CatalogAsync(config,table,ct)).Current.Active != activeId)
        throw new Exception("publication_changed");
}
Console.WriteLine("PASS exact target text and decimal scale 38");
await Exec(src,"CREATE TABLE W6_FP (ID NUMBER(15,0) PRIMARY KEY, V BINARY_FLOAT, D BINARY_DOUBLE)");
await Exec(src,"INSERT ALL INTO W6_FP VALUES(1,0.1f,0.1d) INTO W6_FP VALUES(2,-0.125f,-1.25d) INTO W6_FP VALUES(3,0,0) INTO W6_FP VALUES(4,NULL,NULL) SELECT 1 FROM DUAL");
await Exec(src,"COMMIT");
table = table with { Name="fp", SourceTable="W6_FP", TargetTable="fp_target", OracleMlogTable="MLOG$_W6_FP",
    MappingOverrides=[] };
config = config with { Tables = [table] };
var fp = await replicas.RunAsync(config,table,"rebuild",null,"none",false,ct,true);
await replicas.RunAsync(config,table,"publish",fp.Receipt!.Generation,"none",false,ct);
var floatReplay = await replicas.RunAsync(config,table,"refresh",null,fp.Receipt.Generation,false,ct,true);
if (floatReplay.Receipt!.Batches != 0) throw new Exception("float_phantom_change");
var fpTable = fp.View[..^7] + floatReplay.Receipt.Generation;
await Exec(dst,$"UPDATE {fpTable} SET V=CAST('0.10000000149011613' AS DOUBLE) WHERE ID=1");
try
{
    await replicas.RunAsync(config,table,"publish",floatReplay.Receipt.Generation,fp.Receipt.Generation,false,ct);
    throw new Exception("adjacent_double_published");
}
catch (InvalidOperationException error) when (error.Message == "snapshot_check_failed") { }
Console.WriteLine("PASS Oracle BINARY_FLOAT widening, DOUBLE, null, zero and adjacent-double rejection");

internal sealed class LoseOneReply() : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect=false, UseProxy=false })
{
    public readonly System.Collections.Concurrent.ConcurrentBag<string> Sends = new();
    public string? Lost;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = await base.SendAsync(request,token);
        if (request.Method != HttpMethod.Put || !request.Headers.TryGetValues("label",out var labels)) return response;
        var label = labels.Single();
        Sends.Add(label);
        var data = await response.Content.ReadAsStringAsync(token);
        if (response.IsSuccessStatusCode && data.Contains("Success") &&
            Interlocked.CompareExchange(ref Lost,label,null) == null)
        {
            response.Dispose();
            throw new HttpRequestException("synthetic_reply_loss");
        }
        return response;
    }
}
