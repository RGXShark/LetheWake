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

try
{
    using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(60));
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
        using var cmd = new MySqlCommand(sql, db) { CommandTimeout = 2400 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
    var dbName = IsolatedRun.Database;
    await Execute(dst, $"CREATE DATABASE IF NOT EXISTS {dbName}");
    await Execute(dst, $"USE {dbName}");
    var table = new TableSyncConfig
    {
        Name = "foreground",
        SourceTable = "foreground",
        SourceName = "my",
        TargetTable = "foreground",
        Columns = ["ID", "QTY", "UPDATED"],
        PrimaryKeys = ["ID"],
        UpdateTimeColumn = "UPDATED",
        LookbackSeconds = 2,
        Parallelism = 1,
        WriteParallelism = 1,
        BatchRowCount = 10000,
        MaxBatchBytes = 1048576,
        Verification = new VerificationPolicy { Mode = VerificationMode.Required, MaxRowsPerSecond = 5000 }
    };
    var background = table with { Name = "background_data", SourceTable = "background_data", TargetTable = "background_data" };
    var cfg = new LetheWakeConfig
    {
        ProjectName = "qa",
        StateDbPath = Path.Combine(IsolatedRun.Evidence, "comparison.db"),
        Sources = new() { ["my"] = new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionStringEnv = "LW_QA_MYSQL" } },
        Doris = new DorisSinkConfig
        {
            QueryHost = "127.0.0.1",
            QueryPort = 29030,
            Database = dbName,
            Username = "root",
            FeHttpEndpoints = "http://127.0.0.1:28030",
            BeHttpEndpoints = "http://127.0.0.1:28040",
            DirectToBe = true,
            MaxRetries = 0,
            Compression = CompressionKind.None
        },
        Tables = [table, background]
    };
    var file = Path.Combine(IsolatedRun.Evidence, "comparison.json");
    await File.WriteAllTextAsync(file, JsonSerializer.Serialize(cfg, new JsonSerializerOptions
    { Converters = { new JsonStringEnumConverter() } }), ct);
    using var sink = new DorisStreamLoadSink();
    var engine = new SyncEngineService([new MySqlSourceAdapter()], sink, new SqliteStateStore(cfg.StateDbPath));
    var watch = Stopwatch.StartNew();
    await Execute(src, "CREATE TABLE foreground(ID BIGINT PRIMARY KEY,QTY INT NOT NULL,UPDATED DATETIME(6) NOT NULL)");
    await Execute(dst, "CREATE TABLE foreground(ID BIGINT NOT NULL,QTY INT NOT NULL,UPDATED DATETIME(6) NOT NULL) UNIQUE KEY(ID) DISTRIBUTED BY HASH(ID) BUCKETS 8 PROPERTIES ('replication_num'='1','enable_unique_key_merge_on_write'='true')");
    await Execute(src, "INSERT INTO foreground VALUES(-1,0,'2024-01-01')");
    var full = await engine.RunTableSyncAsync(cfg, table, SyncMode.Full, ct);
    if (!full.Succeeded) throw new Exception(full.ErrorMessage);
    await Execute(dst, "SET query_timeout=1800");
    var seedTarget = Execute(dst, "INSERT INTO foreground SELECT IF(number=7,100000000,number),number%10007+IF(number=18,1,IF(number=19,-1,0)),CAST('2024-01-01' AS DATETIMEV2(6)) FROM numbers('number'='100000000')");
    await Execute(src, "CREATE TABLE digits (n INT PRIMARY KEY)");
    await Execute(src, "INSERT INTO digits VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)");
    await Execute(src, "CREATE TABLE offsets_lw (n INT PRIMARY KEY)");
    await Execute(src, "INSERT INTO offsets_lw SELECT a.n*1000+b.n*100+c.n*10+d.n FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d");
    for (int b = 0; b < 100; b++)
    {
        if (seedTarget.IsFaulted) await seedTarget;
        await Execute(src, $"INSERT INTO foreground SELECT i,i%10007,'2024-01-01' FROM (SELECT {b * 1000000}+a.n*10000+b.n AS i FROM offsets_lw a CROSS JOIN offsets_lw b WHERE a.n<100) t ORDER BY i");
        if (b % 5 == 4) Console.WriteLine($"Seed {b + 1}% {watch.Elapsed}");
    }
    await seedTarget;
    await Execute(src, "CREATE INDEX by_time ON foreground(UPDATED)");
    foreach (var db in new[] { src, dst })
    {
        using var check = new MySqlCommand("SELECT COUNT(*) FROM foreground", db) { CommandTimeout = 600 };
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) != 100000001) throw new InvalidDataException("seed_count");
    }
    Console.WriteLine($"Seed verified {watch.Elapsed}");
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}
