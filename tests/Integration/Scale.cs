using System.Diagnostics;
using System.Text.Json;
using LetheWake.Core.Reconciliation;
using Microsoft.Data.Sqlite;

var rows = args.Length == 0 ? 100_000_000 : int.Parse(args.Single(), System.Globalization.CultureInfo.InvariantCulture);
if (rows < 100 || rows > 1_000_000_000) throw new ArgumentOutOfRangeException(nameof(rows));
var path = Path.Combine(IsolatedRun.Evidence, "scale.db");
if (File.Exists(path)) throw new IOException("scale_fixture_exists");
var started = Stopwatch.StartNew();
using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
db.Open();
void Execute(string sql)
{
    using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}
Execute("PRAGMA cache_size=-32768; CREATE TABLE source (id INTEGER PRIMARY KEY, v INTEGER NOT NULL); CREATE TABLE dest (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)");
Execute($"WITH RECURSIVE x(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM x WHERE n<{rows}) INSERT INTO source SELECT n, n%10007 FROM x");
Console.WriteLine($"Source materialized at {started.Elapsed}");
Execute("INSERT INTO dest SELECT * FROM source");
Execute($"DELETE FROM dest WHERE id=7; INSERT INTO dest VALUES({rows+1},7); UPDATE dest SET v=v+1 WHERE id=18; UPDATE dest SET v=v-1 WHERE id=19");
Execute("PRAGMA query_only=ON");
using var snapshot = db.BeginTransaction(deferred:true);
IEnumerable<ComparisonRow<long, long>> Stream(string name)
{
    using var cmd = db.CreateCommand();
    cmd.Transaction = snapshot;
    cmd.CommandText = $"SELECT id,v FROM {name} ORDER BY id";
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) yield return new(reader.GetInt64(0), reader.GetInt64(1));
}
Console.WriteLine($"Target materialized at {started.Elapsed}");
var elapsed = Stopwatch.StartNew();
var differences = new List<string>();
var report = OrderedDiff.Compare(Stream("source"), Stream("dest"), Comparer<long>.Default,
    (a,b) => a==b, (kind,key) => differences.Add($"{kind}:{key}"), CancellationToken.None);
var actual = new { report, differences, elapsed.Elapsed.TotalSeconds, bytes = new FileInfo(path).Length,
    peakWorkingSet = Process.GetCurrentProcess().PeakWorkingSet64, total = started.Elapsed.TotalSeconds };
var json = JsonSerializer.Serialize(actual);
Console.WriteLine(json);
File.WriteAllText(Path.Combine(IsolatedRun.Evidence,"scale.json"),json);
if (report != new ComparisonResult(rows,rows,1,1,2) ||
    !differences.SequenceEqual(["Missing:7","Changed:18","Changed:19",$"Extra:{rows+1}"]))
    throw new InvalidDataException("scale_mismatch");
