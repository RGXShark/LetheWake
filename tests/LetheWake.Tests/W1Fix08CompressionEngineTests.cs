using System.IO.Compression;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for P1-3 (04 + 05 wiring): the real normal entry
/// ConfigDocument.Parse -> SyncEngineService.RunTableSyncAsync -> RunCompressionResolver ->
/// DorisStreamLoadSink -> loopback HTTP. Nothing pre-computed is injected into the target; the
/// assertions look at the actual HTTP compress_type header and the decompressed row count.
/// </summary>
public sealed class W1Fix08CompressionEngineTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix08-compress-");

    public void Dispose()
    {
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string NewDb() => Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public async Task W1Fix08_Auto_413_AllNodes_Zstd_Once_ActualHeaderAndDecodedRowsMatch()
    {
        var db = NewDb();
        try
        {
            var sql = BackendVersions("4.1.3");
            using var server = CompressionEchoServer();
            using var http = W1BTestSupport.NoRedirectClient();
            using var sink = new DorisStreamLoadSink(http, null, sql);
            var cfg = ConfigFromParse(db, server.BaseUrl, "Auto");
            var table = cfg.Tables.Single();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(5, report.RowsLoaded);
            Assert.Equal(1, sql.Statements.Count(s => s.Sql == "SHOW BACKENDS"));
            Assert.All(Puts(server), put => Assert.Equal("zstd", put.Header("compress_type")));
            Assert.Equal(5, Puts(server).Sum(put => CountLines(DecompressBody(put.Body, put.Header("compress_type")))));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Theory]
    [InlineData("4.0.8")]
    [InlineData("4.0.8,4.1.3")]
    public async Task W1Fix08_Auto_408AndMixedNodes_ChooseGzip_EndToEnd(string versionsCsv)
    {
        var db = NewDb();
        try
        {
            var sql = BackendVersions(versionsCsv.Split(','));
            using var server = CompressionEchoServer();
            using var http = W1BTestSupport.NoRedirectClient();
            using var sink = new DorisStreamLoadSink(http, null, sql);
            var cfg = ConfigFromParse(db, server.BaseUrl, "Auto");
            var table = cfg.Tables.Single();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(5, report.RowsLoaded);
            Assert.Equal(1, sql.Statements.Count(s => s.Sql == "SHOW BACKENDS"));
            Assert.All(Puts(server), put => Assert.Equal("gz", put.Header("compress_type")));
            Assert.Equal(5, Puts(server).Sum(put => CountLines(DecompressBody(put.Body, put.Header("compress_type")))));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_Auto_UnknownVersion_FallsBackNone_NoCompressionHeader()
    {
        var db = NewDb();
        try
        {
            var sql = BackendVersions("9.9.9-unknown");
            using var server = CompressionEchoServer();
            using var http = W1BTestSupport.NoRedirectClient();
            using var sink = new DorisStreamLoadSink(http, null, sql);
            var cfg = ConfigFromParse(db, server.BaseUrl, "Auto");
            var table = cfg.Tables.Single();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(1, sql.Statements.Count(s => s.Sql == "SHOW BACKENDS"));
            Assert.All(Puts(server), put => Assert.Null(put.Header("compress_type")));
            Assert.Equal(5, Puts(server).Sum(put => CountLines(put.Body)));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_Auto_PermissionDenied_FallsBackNone_NoHeader_AndSucceeds()
    {
        var db = NewDb();
        try
        {
            var sql = PermissionDeniedSql();
            using var server = CompressionEchoServer();
            using var http = W1BTestSupport.NoRedirectClient();
            using var sink = new DorisStreamLoadSink(http, null, sql);
            var cfg = ConfigFromParse(db, server.BaseUrl, "Auto");
            var table = cfg.Tables.Single();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(1, sql.Statements.Count(s => s.Sql == "SHOW BACKENDS"));
            Assert.All(Puts(server), put => Assert.Null(put.Header("compress_type")));
            Assert.Equal(5, Puts(server).Sum(put => CountLines(put.Body)));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_ExplicitZstd_On408_IsBlockedBeforeAnyPut()
    {
        var db = NewDb();
        try
        {
            var sql = BackendVersions("4.0.8");
            using var server = CompressionEchoServer();
            using var http = W1BTestSupport.NoRedirectClient();
            using var sink = new DorisStreamLoadSink(http, null, sql);
            var cfg = ConfigFromParse(db, server.BaseUrl, "Explicit");
            var table = cfg.Tables.Single();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.False(report.Succeeded);
            Assert.Contains(RunCompressionResolver.ExplicitUnsupportedCode, report.ErrorMessage ?? string.Empty);
            Assert.Single(sql.Statements);
            Assert.Equal(0, server.Requests.Count);
            Assert.True((await new SqliteStateStore(db).GetWatermarkAsync(cfg.ProjectName, table.Name, default)) is null);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_InspectionReadOnly_Auto_UsesRecoveryOnly_NoProbe_HealProbes()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            cfg = cfg with
            {
                Doris = cfg.Doris with
                {
                    CompressionMode = CompressionSelectionMode.Auto,
                    Compression = CompressionKind.Zstd
                }
            };
            var table = cfg.Tables.Single();
            var sink = new ProbeCountingSink();
            var engine = new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db));

            var readOnly = await engine.RunInspectionAsync(cfg, table, autoHealOverride: false, default);

            Assert.Equal(0, sink.Probes);
            Assert.NotNull(readOnly);

            var healed = await engine.RunInspectionAsync(cfg, table, autoHealOverride: true, default);

            Assert.True(healed.Succeeded, healed.ErrorMessage);
            Assert.True(sink.Probes >= 1);
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    private sealed class ProbeCountingSink : FakeDorisSink, IRunCompressionCapabilityProbe
    {
        public int Probes;

        public Task<DorisCompressionEvidence?> ProbeAsync(DorisSinkConfig sink, CancellationToken ct)
        {
            Probes++;
            return Task.FromResult<DorisCompressionEvidence?>(null);
        }
    }

    private W1BFakeSqlExecutor BackendVersions(params string[] versions) => new()
    {
        Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? new DorisSqlQueryResult { Rows = ReadyDescribeRows() }
            : new DorisSqlQueryResult
            {
                Rows = versions.Select((version, index) =>
                    W1BTestSupport.Row(("BackendId", (index + 1).ToString()), ("Alive", "true"), ("Version", version)))
                    .ToArray()
            }
    };

    private static W1BFakeSqlExecutor PermissionDeniedSql() => new()
    {
        Handler = statement => statement.Sql.StartsWith("DESC ", StringComparison.Ordinal)
            ? new DorisSqlQueryResult { Rows = ReadyDescribeRows() }
            : new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.PermissionDenied,
                ErrorCode = "sql_permission_denied",
                MySqlErrorNumber = 1142
            }
    };

    private static IReadOnlyDictionary<string, string?>[] ReadyDescribeRows() =>
    [
        W1BTestSupport.Row(("Field", "ORDER_ID"), ("Type", "BIGINT"), ("Null", "NO"), ("Key", "PRI")),
        W1BTestSupport.Row(("Field", "QTY"), ("Type", "DECIMAL(18,4)"), ("Null", "YES"), ("Key", "")),
        W1BTestSupport.Row(("Field", "CREATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "NO"), ("Key", "PRI")),
        W1BTestSupport.Row(("Field", "UPDATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "YES"), ("Key", ""))
    ];

    private static W1BRecordedRequest[] Puts(W1BLoopbackDorisServer server) =>
        server.Requests.Where(request => request.Method == "PUT").ToArray();

    private static W1BLoopbackDorisServer CompressionEchoServer() => new(request =>
    {
        var label = request.Header("label") ?? string.Empty;
        var compressType = request.Header("compress_type");
        var body = compressType is null ? request.Body : DecompressBody(request.Body, compressType);
        var rows = CountLines(body);
        return W1BResponse.FromJson(200,
            $"{{\"Label\":\"{label}\",\"Status\":\"Success\",\"NumberLoadedRows\":{rows}," +
            $"\"NumberFilteredRows\":0,\"NumberTotalRows\":{rows}}}");
    });

    private static byte[] DecompressBody(byte[] body, string? compressType)
    {
        if (compressType is null)
        {
            return body;
        }

        using var input = new MemoryStream(body);
        using Stream stream = compressType switch
        {
            "zstd" => new ZstandardStream(input, CompressionMode.Decompress),
            "gz" => new GZipStream(input, CompressionMode.Decompress),
            _ => throw new InvalidOperationException($"unexpected compress_type: {compressType}")
        };
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static int CountLines(byte[] body) => body.Count(b => b == DorisRowEncoder.LineDelimiter);

    private LetheWakeConfig ConfigFromParse(string db, string endpoint, string mode)
    {
        var stateJson = JsonSerializer.Serialize(db);
        var json = $$"""
            {
              "ProjectName": "w1fix08-compress",
              "StateDbPath": {{stateJson}},
              "Sources": {
                "mes_oracle": { "Kind": "Oracle", "InstanceId": "w1fix08-oracle-01" }
              },
              "Doris": {
                "FeHttpEndpoints": "{{endpoint}}",
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "ods_mfg",
                "Username": "{{W1BTestSupport.Username}}",
                "Password": "{{W1BTestSupport.Password}}",
                "Compression": "Zstd",
                "CompressionMode": "{{mode}}",
                "MaxRetries": 0,
                "HttpTimeoutSeconds": 5
              },
              "Tables": [
                {
                  "Name": "mes_work_order",
                  "PipelineId": "mes_work_order",
                  "Initialization": "RequireFull",
                  "SourceName": "mes_oracle",
                  "SourceTable": "WORK_ORDER",
                  "TargetTable": "ods_mes_work_order",
                  "Columns": ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
                  "PrimaryKeys": ["ORDER_ID"],
                  "PartitionColumn": "CREATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Parallelism": 1,
                  "WriteParallelism": 1,
                  "BatchRowCount": 5,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """;
        return ConfigDocument.Parse(json, Path.Combine(_directory.FullName, "w1fix08-compress.json"));
    }
}