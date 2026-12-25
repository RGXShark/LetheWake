using System.Data.Common;
using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;

// Disposable fixtures only. No application command, external SQL, connection or table argument.
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var ct = timeout.Token;
var db = IsolatedRun.Database;
const string local = "Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;ConnectionTimeout=8;";
var oracle = new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_ORA"));
Require(oracle.UserID == "LW_QA" && oracle.DataSource == "127.0.0.1:21521/FREEPDB1", "test_endpoint");

static void Require(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

async Task Run(DbConnection conn, string sql)
{
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 30;
    await cmd.ExecuteNonQueryAsync(ct);
}

async Task<List<Dictionary<string, string>>> Read(DbConnection conn, string sql)
{
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 30;
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    var rows = new List<Dictionary<string, string>>();
    while (await reader.ReadAsync(ct))
    {
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
            row.Add(reader.GetName(i), Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "");
        rows.Add(row);
    }
    return rows;
}

await using var source = new OracleConnection(oracle.ConnectionString);
await source.OpenAsync(ct);
await Run(source, "CREATE TABLE W4_UNIT (UNIT_RRN NUMBER(15) PRIMARY KEY, VAL NUMBER(15))");
await Run(source, "CREATE MATERIALIZED VIEW LOG ON W4_UNIT WITH PRIMARY KEY");
await Run(source, "INSERT INTO W4_UNIT VALUES (1, 1)");
await Run(source, "UPDATE W4_UNIT SET VAL=2 WHERE UNIT_RRN=1");
await Run(source, "COMMIT");
var before = await Read(source, "SELECT COUNT(*) N FROM MLOG$_W4_UNIT");
var facts = await new OracleSourceAdapter().ProbeCapabilityFactsAsync(
    new SourceConnectionConfig { Kind = SourceKind.Oracle, ConnectionStringEnv = "LW_QA_ORA" },
    new TableSyncConfig { Name = "w4", SourceName = "oracle", SourceTable = "W4_UNIT",
        TargetTable = "w4_live", PrimaryKeys = ["UNIT_RRN"], OracleMlogTable = "MLOG$_W4_UNIT",
        IncrementalStrategy = IncrementalStrategy.OracleMlog }, ct);
Require((await Read(source, "SELECT SEQUENCE FROM USER_MVIEW_LOGS WHERE MASTER='W4_UNIT'")).Single()["SEQUENCE"] == "NO",
    "oracle_fixture_sequence_off");
Require(!facts.Mlog.HasSequenceColumn && !facts.Mlog.SourceLogCleanupAllowed &&
    facts.Mlog.SafeNonZeroStartSequence is null, "no_automatic_cursor_or_cleanup");
Require(before.Single()["N"] != "0" && before.Single()["N"] ==
    (await Read(source, "SELECT COUNT(*) N FROM MLOG$_W4_UNIT")).Single()["N"], "shared_log_unchanged");
Console.WriteLine($"role={facts.TimeBoundary.DatabaseRole} mlog={facts.Mlog.BlockerCode}");

await using var admin = new MySqlConnection(local);
await admin.OpenAsync(ct);
var version = (await Read(admin, "SELECT @@version_comment AS v")).Single()["v"];
Console.WriteLine(version);
Require(version.Contains("doris-" + args.Single(), StringComparison.OrdinalIgnoreCase), "doris_version");
await Run(admin, $"CREATE DATABASE IF NOT EXISTS {db}");
await Run(admin, $"USE {db}");
var dbId = long.Parse((await Read(admin, "SHOW PROC '/dbs'")).Single(r => r["DbName"] == db)["DbId"], CultureInfo.InvariantCulture);
var nodes = await Read(admin, "SHOW BACKENDS");
Require(nodes.Count == 1 && nodes[0]["Alive"] == "true" && nodes[0]["Version"].Contains(args.Single()), "single_live_be");
Console.WriteLine("Available: " + nodes[0]["AvailCapacity"]);
await Run(admin, "CREATE TABLE w4_live (id BIGINT NOT NULL, v INT) UNIQUE KEY(id) DISTRIBUTED BY HASH(id) BUCKETS 1 PROPERTIES ('replication_num'='1')");
await Run(admin, "CREATE TABLE w4_shadow LIKE w4_live");
await Run(admin, "INSERT INTO w4_live VALUES(1,10),(2,11)");
await Run(admin, "INSERT INTO w4_shadow VALUES(1,20),(3,22)");
await Run(admin, "CREATE VIEW w4_reader AS SELECT id, v FROM w4_live");

async Task<(string Live, string Shadow)> Ids(MySqlConnection conn)
{
    var tables = await Read(conn, $"SHOW PROC '/dbs/{dbId}'");
    return (tables.Single(r => r["TableName"] == "w4_live")["TableId"],
        tables.Single(r => r["TableName"] == "w4_shadow")["TableId"]);
}
var original = await Ids(admin);
Require(original.Live != original.Shadow, "distinct_ids");
foreach (var name in new[] { "w4_live", "w4_shadow" })
{
    var parts = await Read(admin, $"SHOW PARTITIONS FROM {name}");
    Require(parts.Count == 1 && parts[0]["State"] == "NORMAL", "healthy_single_partition_" + name);
}

async Task<string> Snapshot(MySqlConnection conn)
{
    var rows = await Read(conn, "SELECT id, v FROM w4_reader ORDER BY id");
    return string.Join(",", rows.Select(r => r["id"] + "=" + r["v"]));
}
const string oldRows = "1=10,2=11", newRows = "1=20,3=22";
Require(await Snapshot(admin) == oldRows, "dependent_view_before");
await using var reader = new MySqlConnection(local + $"Database={db};");
await reader.OpenAsync(ct);
var observations = new List<string>();
var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sampling = Task.Run(async () =>
{
    for (var i = 0; i < 40; i++)
    {
        observations.Add(await Snapshot(reader));
        ready.TrySetResult();
        await Task.Delay(15, ct);
    }
}, ct);
await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
const string exchange = "ALTER TABLE w4_live REPLACE WITH TABLE w4_shadow PROPERTIES ('swap'='true')";
// Simulate losing the post-DDL receipt. Reconnect and establish ownership by IDs before rollback.
await Run(admin, exchange);
await admin.CloseAsync();
await using var recovered = new MySqlConnection(local + $"Database={db};");
await recovered.OpenAsync(ct);
await sampling;
Require(await Ids(recovered) == (original.Shadow, original.Live), "reconnect_swapped_ids");
Require(observations.Contains(oldRows) && observations.Contains(newRows) &&
    observations.All(s => s == oldRows || s == newRows), "reader_old_or_new_only");
Require(await Snapshot(recovered) == newRows, "dependent_view_after_with_delete");
Require(await Ids(recovered) == (original.Shadow, original.Live), "rollback_identity_fence");
await Run(recovered, exchange);
Require(await Ids(recovered) == original && await Snapshot(recovered) == oldRows, "rollback_preserved_old_table");
Console.WriteLine($"ids={original} samples={observations.Count}");

// Test the negative privilege path with a throwaway account in this container.
// Never write a generated credential or its DDL to the transcript.
var password = "W4x!" + Guid.NewGuid().ToString("N");
await Run(recovered, $"CREATE USER 'w4_reader'@'%' IDENTIFIED BY '{password}'");
await Run(recovered, $"GRANT SELECT_PRIV ON {db}.* TO 'w4_reader'@'%'");
var limited = new MySqlConnectionStringBuilder(local)
{
    Database = db, UserID = "w4_reader", Password = password
};
await using (var guest = new MySqlConnection(limited.ConnectionString))
{
    await guest.OpenAsync(ct);
    Require((await Read(guest, "SELECT id FROM w4_live")).Count == 2, "limited_read");
    var denied = false;
    try
    {
        await Run(guest, exchange);
    }
    catch (MySqlException error) when (error.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)
        || error.Message.Contains("privilege", StringComparison.OrdinalIgnoreCase))
    {
        denied = true;
    }
    Require(denied && await Ids(recovered) == original, "select_only_cannot_swap");
}

// A concurrent write may follow the old table ID. No automatic promotion is safe
// without a writer fence, even if the swap itself is atomic for readers.
await using var writer = new MySqlConnection(local + $"Database={db};");
await writer.OpenAsync(ct);
await Task.WhenAll(Run(writer, "INSERT INTO w4_live VALUES(99,99)"), Run(recovered, exchange));
var liveCount = (await Read(recovered, "SELECT id FROM w4_live WHERE id=99")).Count;
var shadowCount = (await Read(recovered, "SELECT id FROM w4_shadow WHERE id=99")).Count;
Console.WriteLine($"concurrent_writer live={liveCount} retained={shadowCount}");
Require(liveCount + shadowCount == 1, "writer_observed_once_across_both_tables");

await Run(recovered, "CREATE TABLE w4_part (id BIGINT NOT NULL, v INT) UNIQUE KEY(id) " +
    "PARTITION BY RANGE(id) (PARTITION p1 VALUES LESS THAN (10), PARTITION p2 VALUES LESS THAN (100)) " +
    "DISTRIBUTED BY HASH(id) BUCKETS 1 PROPERTIES ('replication_num'='1')");
await Run(recovered, "CREATE TABLE w4_next LIKE w4_part");
await Run(recovered, "INSERT INTO w4_part VALUES(2,1),(20,2)");
await Run(recovered, "INSERT INTO w4_next VALUES(3,1),(30,2)");
await Run(recovered, "ALTER TABLE w4_part REPLACE WITH TABLE w4_next PROPERTIES ('swap'='true')");
Require((await Read(recovered, "SHOW PARTITIONS FROM w4_part")).Count == 2 &&
    (await Read(recovered, "SELECT id FROM w4_part ORDER BY id")).Select(r => r["id"]).SequenceEqual(["3", "30"]) &&
    (await Read(recovered, "SELECT id FROM w4_next ORDER BY id")).Select(r => r["id"]).SequenceEqual(["2", "20"]),
    "partitioned_swap_preserves_both_snapshots");

// A manual MV has an independent refresh lifecycle. Check the result after a
// rebuild instead of assuming that a successful name swap refreshes dependents.
var wide = new WideTableConfig
{
    Name = "w4_rollup", Kind = WideTableKind.AsyncMv, DistributedByColumn = "id",
    QuerySql = $"SELECT id, v FROM {db}.w4_part"
};
var ddl = DorisSqlWriter.WriteCreateAsyncMaterializedViewDdl(db, wide)
    .Replace("PROPERTIES (", "PROPERTIES (\"replication_num\"=\"1\",", StringComparison.Ordinal);
await Run(recovered, ddl);
async Task<string> MvRows()
{
    var rows = await Read(recovered, "SELECT id FROM w4_rollup ORDER BY id");
    return string.Join(",", rows.Select(r => r["id"]));
}
async Task WaitForMv(string expected)
{
    for (int attempt = 0; attempt < 60; attempt++)
    {
        if (await MvRows() == expected) return;
        await Task.Delay(500, ct);
    }
    throw new InvalidOperationException("mv_data_not_ready");
}
await WaitForMv("3,30");
await Run(recovered, "ALTER TABLE w4_part REPLACE WITH TABLE w4_next PROPERTIES ('swap'='true')");
Console.WriteLine("manual_mv_immediately_after_swap=" + await MvRows());
await Run(recovered, "REFRESH MATERIALIZED VIEW w4_rollup COMPLETE");
await WaitForMv("2,20");
Console.WriteLine("PASS manual_mv_after_complete_refresh");
