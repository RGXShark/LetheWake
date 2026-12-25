using System.Diagnostics;
using System.Text.Json;
using LetheWake.Core.Reconciliation;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;

try
{
    var source = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_MYSQL")!);
    var oracle = new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_ORA"));
    if (source.Server != "127.0.0.1" || source.Port != 23306 || source.Database != "lw_qa" ||
        oracle.DataSource != "127.0.0.1:21521/FREEPDB1" || oracle.UserID != "LW_QA")
        throw new InvalidOperationException("isolated_endpoint_required");
    using var src = new MySqlConnection(source.ConnectionString);
    using var dst = new MySqlConnection("Server=127.0.0.1;Port=29030;User ID=root;Pooling=false;");
    src.Open();
    dst.Open();
    static void Exec(MySqlConnection db, string sql)
    {
        using var cmd = new MySqlCommand(sql, db) { CommandTimeout = 1800 };
        cmd.ExecuteNonQuery();
    }
    var database = IsolatedRun.Database;
    Exec(dst, $"CREATE DATABASE {database}");
    Exec(dst, $"USE {database}");
    using (var ora = new OracleConnection(oracle.ConnectionString))
    {
        ora.Open();
        using var q = new OracleCommand("SELECT CAST(0.1f AS BINARY_DOUBLE),0.1f FROM DUAL",ora);
        using var row = q.ExecuteReader();
        row.Read();
        Console.WriteLine($"Oracle widened={row.GetValue(0):R}, native={row.GetValue(1):R}");
        Exec(dst,"CREATE TABLE fp (id INT, v DOUBLE) DUPLICATE KEY(id) DISTRIBUTED BY HASH(id) BUCKETS 1 PROPERTIES ('replication_num'='1')");
        Exec(dst,"INSERT INTO fp VALUES (1,CAST('0.10000000149011612' AS DOUBLE))");
        using var d = new MySqlCommand("SELECT v, CAST(v AS STRING) FROM fp",dst);
        using var r = d.ExecuteReader();
        r.Read();
        Console.WriteLine($"Doris double={r.GetValue(0):R} string={r.GetString(1)}");
    }
    const int rows = 100_000_000;
    var watch = Stopwatch.StartNew();
    Exec(dst,"SET query_timeout=1800");
    Exec(dst,"CREATE TABLE audit_rows (id BIGINT NOT NULL,v INT NOT NULL) DUPLICATE KEY(id) DISTRIBUTED BY HASH(id) BUCKETS 8 PROPERTIES ('replication_num'='1')");
    Exec(dst,$"INSERT INTO audit_rows SELECT IF(number=7,{rows},number),number%10007+IF(number=18,1,IF(number=19,-1,0)) FROM numbers('number'='{rows}')");
    Console.WriteLine($"Doris seeded {watch.Elapsed}");
    Exec(src,"CREATE TABLE audit_rows (id BIGINT PRIMARY KEY,v INT NOT NULL)");
    Exec(src,"CREATE TABLE digits (n INT PRIMARY KEY)");
    Exec(src,"INSERT INTO digits VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)");
    Exec(src,"CREATE TABLE offsets_lw (n INT PRIMARY KEY)");
    Exec(src,"INSERT INTO offsets_lw SELECT a.n*1000+b.n*100+c.n*10+d.n FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d");
    for (int block = 0; block < 100; block++)
    {
        Exec(src,$"INSERT INTO audit_rows SELECT i,i%10007 FROM (SELECT {block*1000000}+a.n*10000+b.n AS i FROM offsets_lw a CROSS JOIN offsets_lw b WHERE a.n<100) t ORDER BY i");
        if (block%10==9) Console.WriteLine($"MySQL {block+1}% {watch.Elapsed}");
    }
    static IEnumerable<ComparisonRow<long,int>> Stream(MySqlConnection db)
    {
        using var cmd = new MySqlCommand("SELECT id,v FROM audit_rows ORDER BY id",db) { CommandTimeout = 1800 };
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) yield return new(reader.GetInt64(0),reader.GetInt32(1));
    }
    var scan = Stopwatch.StartNew();
    var errors = new List<string>();
    var result = OrderedDiff.Compare(Stream(src), Stream(dst), Comparer<long>.Default, (x,y)=>x==y,
        (kind,key)=>{ if(errors.Count<10) errors.Add($"{kind}:{key}"); },default);
    Console.WriteLine(JsonSerializer.Serialize(new {result,errors,seconds=scan.Elapsed.TotalSeconds,
        total=watch.Elapsed.TotalSeconds,peak=Process.GetCurrentProcess().PeakWorkingSet64}));
    if (result != new ComparisonResult(rows,rows,1,1,2) ||
        !errors.SequenceEqual(["Missing:7","Changed:18","Changed:19",$"Extra:{rows}"]))
        throw new InvalidDataException("wrong_result");
}
catch(Exception e)
{
    Console.Error.WriteLine(e);
    Environment.ExitCode = 1;
}
