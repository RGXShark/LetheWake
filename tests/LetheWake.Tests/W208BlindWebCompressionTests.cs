using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;
using LetheWake.Host.Web;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

// W2-08 independent blind acceptance for main line Z (private inputs from
// evidence/08/blind-inputs.private.md: project bw2_z_blind_5e83, database ods_blind_5e83,
// connection bw2_blind_doris_5e83, env LW_BLIND_5E83_PW). Real Web host + real
// DorisStreamLoadSink + SyncEngineService on a loopback echo endpoint.
[Collection("Isolated credential home")]
public sealed class W208BlindWebCompressionTests
{
    private const string NewConnectionName = "bw2_blind_doris_5e83";
    private const string BlindDatabase = "ods_blind_5e83";

    private sealed class Host : IAsyncDisposable
    {
        public required string Directory { get; init; }
        public required string ConfigPath { get; init; }
        public required SqliteStateStore Store { get; init; }
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            try { await App.StopAsync(); } catch { }
            try { await App.DisposeAsync(); } catch { }
            TestDatabase.Release(Path.Combine(Directory, "state.db"));
            try { System.IO.Directory.Delete(Directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<Host> StartAsync(string directory, string configPath,
        ISourceAdapter[] adapters, IDorisSink sink)
    {
        var cfg = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var store = new SqliteStateStore(cfg.StateDbPath);
        var registry = ConnectorRegistry.Create(adapters, sink);
        var engine = new SyncEngineService(registry, store);
        var app = LetheWakeWebApp.Create(registry,
            ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
            cfg, engine, store, adapters.Select(a => a.Kind.ToString()).ToArray(), adapters, sink,
            configFilePath: configPath);
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        return new Host { Directory = directory, ConfigPath = configPath, Store = store, App = app, Client = client };
    }

    private static async Task<JsonObject> GetAsync(Host host, string path)
    {
        var response = await host.Client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode} {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<(HttpStatusCode Status, JsonObject? Body, string Text)> PostAsync(
        Host host, string path, object body)
    {
        var response = await host.Client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        JsonObject? parsed = null;
        try { parsed = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject; }
        catch (System.Text.Json.JsonException) { }
        return (response.StatusCode, parsed, text);
    }

    private static async Task SaveNewDorisAsync(Host host, string name, string endpoint)
    {
        var listing = await GetAsync(host, "/api/database-connections");
        var draft = new JsonObject
        {
            ["version"] = listing["version"]!.GetValue<string>(),
            ["catalogVersion"] = listing["catalogVersion"]!.GetValue<string>(),
            ["kind"] = "Doris", ["name"] = name, ["create"] = true, ["mode"] = "env",
            ["env"] = "LW_BLIND_5E83_PW",
            ["host"] = "127.0.0.1", ["port"] = 9030, ["database"] = BlindDatabase,
            ["username"] = "blind_5e83", ["fe"] = endpoint, ["timeout"] = 311,
            ["instanceId"] = "cluster-blind-5e83"
        };
        var result = await PostAsync(host, "/api/database-connections/save", draft);
        Assert.True(result.Status == HttpStatusCode.OK, result.Text);
    }

    private static LetheWakeConfig BlindConfig(string db, string endpoint,
        CompressionSelectionMode? mode, CompressionKind compression)
    {
        var table = new TableSyncConfig
        {
            Name = "orders_blind_5e83",
            PipelineId = "orders_blind_5e83",
            Initialization = InitializationMode.RequireFull,
            SourceName = "mes_blind_5e83",
            SourceTable = "ORDERS_BLIND_5E83",
            TargetTable = "ods_orders_blind_5e83",
            Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
            PrimaryKeys = ["ORDER_ID"],
            PartitionColumn = "CREATE_TIME",
            UpdateTimeColumn = "UPDATE_TIME",
            Parallelism = 1,
            WriteParallelism = 1,
            BatchRowCount = 5,
            MaxBatchBytes = 16 * 1024 * 1024,
            LookbackSeconds = 120,
            DownstreamMaterializedViews = []
        };
        return new LetheWakeConfig
        {
            ProjectName = "bw2_z_blind_5e83",
            StateDbPath = db,
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_blind_5e83"] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
            },
            Doris = new DorisSinkConfig
            {
                FeHttpEndpoints = endpoint,
                QueryHost = "127.0.0.1",
                QueryPort = 9030,
                Database = BlindDatabase,
                Username = W1BTestSupport.Username,
                Password = W1BTestSupport.Password,
                Compression = compression,
                CompressionMode = mode,
                MaxRetries = 0,
                HttpTimeoutSeconds = 5
            },
            Tables = [table]
        };
    }

    private static IReadOnlyDictionary<string, string?>[] ReadyDescribeRows() =>
    [
        W1BTestSupport.Row(("Field", "ORDER_ID"), ("Type", "BIGINT"), ("Null", "NO"), ("Key", "PRI")),
        W1BTestSupport.Row(("Field", "QTY"), ("Type", "DECIMAL(18,4)"), ("Null", "YES"), ("Key", "")),
        W1BTestSupport.Row(("Field", "CREATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "NO"), ("Key", "PRI")),
        W1BTestSupport.Row(("Field", "UPDATE_TIME"), ("Type", "DATETIME(6)"), ("Null", "YES"), ("Key", ""))
    ];

    private static W1BFakeSqlExecutor BackendSql(string versionsCsv) => new()
    {
        Handler = statement =>
        {
            if (statement.Sql.StartsWith("DESC ", StringComparison.Ordinal))
            {
                return new DorisSqlQueryResult { Rows = ReadyDescribeRows() };
            }

            if (statement.Sql == "SHOW BACKENDS")
            {
                if (versionsCsv == "denied")
                {
                    return new DorisSqlQueryResult
                    {
                        Failure = DorisSqlFailureKind.PermissionDenied,
                        ErrorCode = "sql_permission_denied",
                        MySqlErrorNumber = 1142
                    };
                }

                return new DorisSqlQueryResult
                {
                    Rows = versionsCsv.Split(',').Select((version, index) =>
                        W1BTestSupport.Row(("BackendId", (index + 1).ToString()), ("Alive", "true"),
                            ("Version", version))).ToArray()
                };
            }

            return new DorisSqlQueryResult();
        }
    };

    private static W1BLoopbackDorisServer EchoServer() => new(request =>
    {
        var label = request.Header("label") ?? string.Empty;
        var compressType = request.Header("compress_type");
        var body = compressType is null ? request.Body : DecompressBody(request.Body, compressType);
        var rows = CountLines(body);
        return W1BResponse.FromJson(200,
            $"{{\"Label\":\"{label}\",\"Status\":\"Success\",\"NumberLoadedRows\":{rows}," +
            $"\"NumberFilteredRows\":0,\"NumberTotalRows\":{rows}}}");
    });

    private static byte[] DecompressBody(byte[] body, string compressType)
    {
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

    private static async Task RunAutoLoopbackAsync(string versionsCsv, string? expectedHeader)
    {
        var db = Path.Combine(Path.GetTempPath(), $"lw_w208z_{Guid.NewGuid():N}.db");
        using var server = EchoServer();
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = BackendSql(versionsCsv);
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var cfg = BlindConfig(db, server.BaseUrl, CompressionSelectionMode.Auto, CompressionKind.Zstd);
            var table = cfg.Tables.Single();
            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(5, report.RowsLoaded);
            var puts = server.Requests.Where(r => r.Method == "PUT").ToArray();
            Assert.NotEmpty(puts);
            Assert.All(puts, put =>
            {
                var header = put.Header("compress_type");
                if (expectedHeader is null) Assert.Null(header);
                else Assert.Equal(expectedHeader, header);
            });
            Assert.Equal(5, puts.Sum(put =>
            {
                var header = put.Header("compress_type");
                return CountLines(header is null ? put.Body : DecompressBody(put.Body, header));
            }));
            Assert.Equal(1, sql.Statements.Count(s => s.Sql == "SHOW BACKENDS"));
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Theory]
    [InlineData("4.1.3", "zstd")]
    [InlineData("4.0.8", "gz")]
    [InlineData("4.0.8,4.1.3", "gz")]
    [InlineData("9.9.9-unknown", null)]
    [InlineData("denied", null)]
    public async Task W208_Z_Blind_AutoMode_LoopbackHeaderAndDecodedRows(string versionsCsv, string? expectedHeader)
    {
        await RunAutoLoopbackAsync(versionsCsv, expectedHeader);
    }

    [Fact]
    public async Task W208_Z_Blind_LegacyNullMode_UnknownBe_StillSendsConfiguredZstd()
    {
        var db = Path.Combine(Path.GetTempPath(), $"lw_w208z_{Guid.NewGuid():N}.db");
        using var server = EchoServer();
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = BackendSql("9.9.9-unknown");
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var cfg = BlindConfig(db, server.BaseUrl, null, CompressionKind.Zstd);
            var table = cfg.Tables.Single();
            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
            Assert.True(report.Succeeded, report.ErrorMessage);
            var puts = server.Requests.Where(r => r.Method == "PUT").ToArray();
            Assert.NotEmpty(puts);
            Assert.All(puts, p => Assert.Equal("zstd", p.Header("compress_type")));
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Fact]
    public async Task W208_Z_Blind_ExplicitNone_UnknownBe_NoCompressionHeader()
    {
        var db = Path.Combine(Path.GetTempPath(), $"lw_w208z_{Guid.NewGuid():N}.db");
        using var server = EchoServer();
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = BackendSql("9.9.9-unknown");
        using var sink = new DorisStreamLoadSink(http, null, sql);
        try
        {
            var cfg = BlindConfig(db, server.BaseUrl, null, CompressionKind.None);
            var table = cfg.Tables.Single();
            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);
            Assert.True(report.Succeeded, report.ErrorMessage);
            var puts = server.Requests.Where(r => r.Method == "PUT").ToArray();
            Assert.NotEmpty(puts);
            Assert.All(puts, p => Assert.Null(p.Header("compress_type")));
        }
        finally
        {
            TestDatabase.Release(db);
            if (File.Exists(db)) File.Delete(db);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task W208_Z_Blind_WebNewDorisConnection_DefaultsToAuto_AndRoundTrips(int format)
    {
        var dir = Directory.CreateTempSubdirectory("lw-w208z-web-").FullName;
        var statePath = Path.Combine(dir, "state.db");
        var path = Path.Combine(dir, "config.json");
        var document = format == 1
            ? new JsonObject
            {
                ["FormatVersion"] = 1, ["ProjectName"] = "bw2_z_blind_5e83", ["StateDbPath"] = statePath,
                ["Doris"] = new JsonObject(), ["Sources"] = new JsonObject(), ["Tables"] = new JsonArray()
            }
            : new JsonObject
            {
                ["FormatVersion"] = 2, ["ProjectName"] = "bw2_z_blind_5e83", ["StateDbPath"] = statePath,
                ["Connections"] = new JsonObject(), ["Pipelines"] = new JsonArray()
            };
        await File.WriteAllTextAsync(path, document.ToJsonString());
        await using var host = await StartAsync(dir, path, [], new FakeDorisSink());

        await SaveNewDorisAsync(host, NewConnectionName, "http://127.0.0.1:1");

        var saved = (await HostConfiguration.ReadAsync(path, default)).Config;
        Assert.Equal(CompressionSelectionMode.Auto, saved.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, saved.Doris.Compression);
        Assert.True(Enum.IsDefined(saved.Doris.Compression));
        Assert.Equal(BlindDatabase, saved.Doris.Database);
        Assert.Equal("cluster-blind-5e83", saved.Doris.ClusterId);

        var listing = await GetAsync(host, "/api/database-connections");
        var item = listing["items"]!.AsArray().Single(x => x!["kind"]!.GetValue<string>() == "Doris")!;
        Assert.Equal("Auto", item["compressionMode"]!.GetValue<string>());
        Assert.Equal("Zstd", item["compression"]!.GetValue<string>());
    }

    [Fact]
    public async Task W208_Z_Blind_V1WebNewConnection_SavedAuto_ThenRealEngineSendsZstdHeader()
    {
        var dir = Directory.CreateTempSubdirectory("lw-w208z-live-").FullName;
        var db = Path.Combine(dir, "state.db");
        var path = Path.Combine(dir, "config.json");
        using var server = EchoServer();
        // Minimal V1 document (no configured Doris target yet); create the new Doris connection through the real Web host.
        var document = new JsonObject
        {
            ["FormatVersion"] = 1, ["ProjectName"] = "bw2_z_blind_5e83", ["StateDbPath"] = db,
            ["Doris"] = new JsonObject(), ["Sources"] = new JsonObject(), ["Tables"] = new JsonArray()
        };
        await File.WriteAllTextAsync(path, document.ToJsonString());
        await using var host = await StartAsync(dir, path, [], new FakeDorisSink());

        await SaveNewDorisAsync(host, NewConnectionName, server.BaseUrl);

        var saved = (await HostConfiguration.ReadAsync(path, default)).Config;
        Assert.Equal("bw2_z_blind_5e83", saved.ProjectName);
        Assert.Equal(CompressionSelectionMode.Auto, saved.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, saved.Doris.Compression);
        Assert.Equal(BlindDatabase, saved.Doris.Database);
        Assert.Equal(server.BaseUrl, saved.Doris.FeHttpEndpoints);

        // The same saved config (Auto) is then handed to a real SyncEngineService over the loopback endpoint.
        Environment.SetEnvironmentVariable("LW_BLIND_5E83_PW", "synthetic-blind-only");
        var template = BlindConfig(db, server.BaseUrl, CompressionSelectionMode.Auto, CompressionKind.Zstd);
        var runConfig = saved with { Sources = template.Sources, Tables = template.Tables };

        using var http = W1BTestSupport.NoRedirectClient();
        var sql = BackendSql("4.1.3");
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var table = runConfig.Tables.Single();
        var report = await new SyncEngineService([new FakeSourceAdapter()], sink, new SqliteStateStore(db))
            .RunTableSyncAsync(runConfig, table, SyncMode.Full, default);
        Assert.True(report.Succeeded, report.ErrorMessage);
        Assert.Equal(5, report.RowsLoaded);
        var puts = server.Requests.Where(r => r.Method == "PUT").ToArray();
        Assert.NotEmpty(puts);
        Assert.All(puts, p => Assert.Equal("zstd", p.Header("compress_type")));
        Assert.Equal(1, sql.Statements.Count(s => s.Sql == "SHOW BACKENDS"));
        Environment.SetEnvironmentVariable("LW_BLIND_5E83_PW", null);
    }
}
