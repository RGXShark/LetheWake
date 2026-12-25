using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Reconciliation;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using LetheWake.Sources.MySql;
using LetheWake.Storage.Sqlite;
using MySqlConnector;

try
{
    await Run(args.Contains("--hint-only"));
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}

static async Task Run(bool hintOnly)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromHours(1));
    var ct = deadline.Token;
    var cfg = JsonSerializer.Deserialize<LetheWakeConfig>(
        File.ReadAllText(Path.Combine(IsolatedRun.Evidence, "comparison.json")),
        new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } })!;
    var table = cfg.Tables[0];
    var connection = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LW_QA_MYSQL")!);
    if (connection.Server != "127.0.0.1" || connection.Port != 23306 || connection.Database != "lw_qa" ||
        cfg.Doris.Database != IsolatedRun.Database || cfg.Doris.QueryHost != "127.0.0.1" || cfg.Doris.QueryPort != 29030 ||
        cfg.StateDbPath != Path.Combine(IsolatedRun.Evidence, "comparison.db") || table.Name != "foreground")
        throw new InvalidOperationException("isolated_endpoint_required");
    var doris = $"Server=127.0.0.1;Port=29030;User ID=root;Database={IsolatedRun.Database};Pooling=false;";
    using var writer = new MySqlConnection(connection.ConnectionString);
    using var observer = new MySqlConnection(doris);
    await writer.OpenAsync(ct);
    await observer.OpenAsync(ct);
    ThreadPool.GetMinThreads(out var threads, out var io);
    ThreadPool.SetMinThreads(Math.Max(8, threads), io);
    using var trace = new TraceHandler();
    using var http = new HttpClient(trace);
    using var sink = new DorisStreamLoadSink(http);
    var engine = new SyncEngineService([new MySqlSourceAdapter()], sink, new SqliteStateStore(cfg.StateDbPath));
    const int first = 110000000, capacity = 24000;
    var committed = new double[capacity];
    var seen = new double[capacity];
    var samples = new ConcurrentQueue<object>();
    int sent = 0, found = 0, finish = 0, drained = 0;
    var clock = trace.Clock;
    double Now() => clock.Elapsed.TotalMilliseconds;
    void Record(object sample) => samples.Enqueue(sample);
    async Task Write()
    {
        for (int i = 0; Volatile.Read(ref finish) == 0; i++)
        {
            if (i >= capacity) throw new Exception("capacity_exceeded");
            var delay = i * 200 - Now();
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), ct);
            if (Volatile.Read(ref finish) != 0) break;
            var at = Now();
            using var insert = new MySqlCommand($"INSERT INTO foreground VALUES ({first + i},{i},NOW(6))", writer);
            await insert.ExecuteNonQueryAsync(ct);
            committed[i] = Now();
            Volatile.Write(ref sent, i + 1);
            Record(new { kind = "write", i, at, end = committed[i] });
        }
        Volatile.Write(ref drained, 1);
    }
    async Task Observe()
    {
        int next = 0;
        while (Volatile.Read(ref drained) == 0 || next < Volatile.Read(ref sent))
        {
            int upper = Volatile.Read(ref sent);
            var at = Now();
            if (upper > next)
            {
                using var query = new MySqlCommand($"SELECT ID,QTY FROM foreground WHERE ID BETWEEN {first + next} AND {first + upper - 1} ORDER BY ID", observer);
                using var reader = await query.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    int n = checked((int)(reader.GetInt64(0) - first));
                    if (n < next || n >= upper || reader.GetInt32(1) != n) throw new Exception("wrong_visible_value");
                    if (seen[n] == 0) seen[n] = Now();
                }
                while (next < upper && seen[next] != 0) next++;
                Volatile.Write(ref found, next);
                if (next < upper && Now() - committed[next] > 60000) throw new Exception("visibility_timeout");
                Record(new { kind = "poll", at, end = Now(), backlog = upper - next });
            }
            await Task.Delay(40, ct);
        }
    }
    async Task Sync()
    {
        while (Volatile.Read(ref drained) == 0 || Volatile.Read(ref found) < Volatile.Read(ref sent))
        {
            var at = Now();
            var report = await engine.RunTableSyncAsync(cfg, table, SyncMode.Incremental, ct);
            Record(new { kind = "sync", at, end = Now(), report.RowsLoaded, gc = GC.GetTotalPauseDuration().TotalMilliseconds });
            if (!report.Succeeded || report.Verification?.State != VerificationState.ChangedKeys)
                throw new Exception("sync_failed " + report.ErrorMessage);
            await Task.Delay(100, ct);
        }
    }
    void Compare(bool limited)
    {
        using var src = new MySqlConnection(connection.ConnectionString);
        using var dst = new MySqlConnection(doris);
        src.Open();
        dst.Open();
        using (var timeout = new MySqlCommand("SET query_timeout=1200", dst)) timeout.ExecuteNonQuery();
        const string hint = "/*+ SET_VAR(parallel_pipeline_task_num=1) */ ";
        var select = VerificationSqlWriter.Read(cfg.Doris.Database, table, null).Sql;
        if (limited && hintOnly) select = select.Insert("SELECT ".Length, hint);
        // The high watermark excludes only concurrent appends. Include all original
        // business values and timestamps and verify the new suffix separately.
        const string tail = " WHERE ID>=0 AND ID<=100000000 ORDER BY ID";
        IEnumerable<ComparisonRow<long, (int, long)>> Stream(MySqlConnection db, string sql, string side)
        {
            using var cmd = new MySqlCommand(sql + tail, db) { CommandTimeout = 1200 };
            var at = Now();
            using var reader = cmd.ExecuteReader();
            Record(new { kind = "open", side, at, end = Now() });
            long count = 0;
            while (reader.Read())
            {
                if ((count++ & 4194303) == 0) Record(new { kind = "cursor", side, count, at = Now() });
                yield return new(reader.GetInt64(0), (reader.GetInt32(1), reader.GetDateTime(2).Ticks));
            }
        }
        var faults = new List<string>();
        var left = Stream(src, "SELECT ID,QTY,UPDATED FROM foreground", "source");
        var right = Stream(dst, select, "target");
        void RecordFault(DifferenceKind kind, long key)
        {
            if (faults.Count < 10) faults.Add($"{kind}:{key}");
        }
        var result = limited && !hintOnly
            ? OrderedDiff.CompareBackgroundAsync(left, right, Comparer<long>.Default, (a, b) => a == b, RecordFault, ct)
                .GetAwaiter().GetResult()
            : OrderedDiff.Compare(left, right, Comparer<long>.Default, (a, b) => a == b, RecordFault, ct);
        if (result != new ComparisonResult(100000000, 100000000, 1, 1, 2) ||
            !faults.SequenceEqual(["Missing:7", "Changed:18", "Changed:19", "Extra:100000000"]))
            throw new Exception("fault_set_mismatch " + JsonSerializer.Serialize(new { result, faults }));
    }
    var file = Path.Combine(IsolatedRun.Evidence, "raw.jsonl");
    void Save()
    {
        using var log = File.AppendText(file);
        while (samples.TryDequeue(out var entry)) log.WriteLine(JsonSerializer.Serialize(entry));
        while (trace.Events.TryDequeue(out var put)) log.WriteLine(JsonSerializer.Serialize(put));
    }
    var writing = Write();
    var observing = Observe();
    var syncing = Sync();
    async Task Phase(string mode, int round)
    {
        double at = Now();
        Console.WriteLine($"START {mode} round={round} at={at:F1}");
        int start = Volatile.Read(ref sent);
        var scan = mode is "legacy" or "limited" ? Task.Factory.StartNew(() => Compare(mode == "limited"), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default) : Task.CompletedTask;
        var wait = mode == "warmup" ? 15000 : 90000;
        var scanEnd = at;
        while (!scan.IsCompleted || Now() - at < wait)
        {
            if (!scan.IsCompleted) scanEnd = Now();
            else await scan;
            foreach (var job in new[] { writing, observing, syncing }) if (job.IsCompleted) await job;
            await Task.Delay(200, ct);
        }
        await scan;
        var end = Now();
        var count = Volatile.Read(ref sent) - start;
        var stats = new
        {
            kind = "phase",
            mode,
            hintOnly,
            round,
            at,
            end,
            scanEnd,
            start,
            count,
            pending = Volatile.Read(ref sent) - Volatile.Read(ref found),
            peak = Process.GetCurrentProcess().PeakWorkingSet64
        };
        Record(stats);
        Console.WriteLine(JsonSerializer.Serialize(stats));
        Save();
    }
    try
    {
        await Phase("warmup", 0);
        var orders = new[] { new[] { "baseline", "legacy", "limited" }, new[] { "limited", "baseline", "legacy" }, new[] { "legacy", "limited", "baseline" } };
        for (int i = 0; i < orders.Length; i++) foreach (var mode in orders[i]) await Phase(mode, i + 1);
        Volatile.Write(ref finish, 1);
        await writing;
        await Task.WhenAll(observing, syncing);
        using var check = new MySqlCommand($"SELECT COUNT(*) FROM foreground WHERE ID>={first} AND QTY=ID-{first}", observer);
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) != sent || found != sent) throw new Exception("lost_suffix");
        for (var i = 0; i < sent; i++) Record(new { kind = "event", i, at = committed[i], end = seen[i] });
        Console.WriteLine($"PASS committed={sent} verified={found} elapsed={Now():F0}ms");
    }
    finally
    {
        deadline.Cancel();
        Save();
    }
}

sealed class TraceHandler() : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
{
    internal Stopwatch Clock { get; } = Stopwatch.StartNew();
    internal ConcurrentQueue<object> Events { get; } = new();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.Host != "127.0.0.1" || request.RequestUri.Port is not (28040 or 28030))
            throw new InvalidOperationException("unexpected_endpoint");
        int[] ids = [];
        if (request.Method == HttpMethod.Put && request.Content != null)
        {
            var payload = await request.Content.ReadAsByteArrayAsync(ct);
            ids = Encoding.UTF8.GetString(payload).Split((char)DorisRowEncoder.LineDelimiter, StringSplitOptions.RemoveEmptyEntries)
                .Select(row => int.Parse(row.AsSpan(0, row.IndexOf((char)DorisRowEncoder.ColumnSeparator)),
                    System.Globalization.CultureInfo.InvariantCulture) - 110000000).ToArray();
        }
        var at = Clock.Elapsed.TotalMilliseconds;
        var response = await base.SendAsync(request, ct);
        if (request.Method == HttpMethod.Put)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var remote = doc.RootElement.TryGetProperty("LoadTimeMs", out var ms) ? ms.GetInt64() : -1;
            Events.Enqueue(new { kind = "put", at, end = Clock.Elapsed.TotalMilliseconds, remote, ids });
        }
        return response;
    }
}
