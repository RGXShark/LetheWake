using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2-07: Web connection compression defaults/legacy preservation and guarded target creation.
/// These tests are written without running dotnet (the 08 integrator builds and executes them).
/// </summary>
[Collection("Isolated credential home")]
public sealed class W207WebCompressionAndHostTests : IDisposable
{
    private const string HomeEnv = "LETHEWAKE_CREDENTIAL_HOME";
    private const string Project = "w207";
    private const string Secret = "w207-doris-secret";
    private readonly string? _beforeHome = Environment.GetEnvironmentVariable(HomeEnv);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("lw-w207-home-");

    public W207WebCompressionAndHostTests() => Environment.SetEnvironmentVariable(HomeEnv, _home.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HomeEnv, _beforeHome);
        try { _home.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NewDorisConnectionDefaultsToAutoAndStoresAValidCompressionKind(int format)
    {
        var dir = NewDirectory();
        var statePath = Path.Combine(dir, "state.db");
        var path = Path.Combine(dir, "config.json");
        var document = format == 1
            ? new JsonObject
            {
                ["FormatVersion"] = 1, ["ProjectName"] = Project, ["StateDbPath"] = statePath,
                ["Doris"] = new JsonObject(), ["Sources"] = new JsonObject(), ["Tables"] = new JsonArray()
            }
            : new JsonObject
            {
                ["FormatVersion"] = 2, ["ProjectName"] = Project, ["StateDbPath"] = statePath,
                ["Connections"] = new JsonObject(), ["Pipelines"] = new JsonArray()
            };
        await File.WriteAllTextAsync(path, document.ToJsonString());
        await using var host = await StartAsync(dir, path, [], new SyncEngineServiceTests.FakeDorisSink());

        var listing = (await host.GetAsync("/api/database-connections")).AsObject();
        var draft = new JsonObject
        {
            ["version"] = listing["version"]!.GetValue<string>(),
            ["catalogVersion"] = listing["catalogVersion"]!.GetValue<string>(),
            ["kind"] = "Doris", ["name"] = "doris", ["create"] = true, ["mode"] = "local",
            ["host"] = "doris.example", ["port"] = 9030, ["database"] = "ods", ["username"] = "writer",
            ["password"] = Secret, ["fe"] = "http://doris.example:8030", ["timeout"] = 45
        };
        var result = await host.PostAsync("/api/database-connections/save", draft);
        Assert.True(result.Status == HttpStatusCode.OK, result.Text);

        var saved = (await HostConfiguration.ReadAsync(path, default)).Config;
        Assert.Equal(CompressionSelectionMode.Auto, saved.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, saved.Doris.Compression);
        Assert.True(Enum.IsDefined(saved.Doris.Compression));

        var disk = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var raw = RawDoris(disk, format);
        Assert.Equal("Auto", raw["CompressionMode"]!.GetValue<string>());
        // V1 MergeV1 only writes model-relative changed fields: an untouched default Zstd may
        // legitimately have no raw Compression key. The live model carrying Zstd is authoritative.
        var storedKind = raw["Compression"]?.GetValue<string>() ?? CompressionKind.Zstd.ToString();
        Assert.NotEqual("Auto", storedKind);
        Assert.True(Enum.TryParse<CompressionKind>(storedKind, out var parsed) && Enum.IsDefined(parsed));
        Assert.Equal(CompressionKind.Zstd, parsed);

        var after = (await host.GetAsync("/api/database-connections")).AsObject();
        var item = after["items"]!.AsArray().Single(x => x!["kind"]!.GetValue<string>() == "Doris")!;
        Assert.Equal("Auto", item["compressionMode"]!.GetValue<string>());
        Assert.Equal("Zstd", item["compression"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(1, "None")]
    [InlineData(1, "Gzip")]
    [InlineData(1, "Zstd")]
    [InlineData(2, "None")]
    [InlineData(2, "Gzip")]
    [InlineData(2, "Zstd")]
    public async Task LegacyNullModeViewNeverWritesAndNonCompressionEditsPreserveModeAndAlgorithm(
        int format, string compression)
    {
        var host = await StartDorisAsync(format, compression, mode: null, custom: "keep-me");
        try
        {
            var before = Convert.ToHexString(await File.ReadAllBytesAsync(host.ConfigPath));
            var listing = (await host.GetAsync("/api/database-connections")).AsObject();
            Assert.Equal(before, Convert.ToHexString(await File.ReadAllBytesAsync(host.ConfigPath)));
            var item = listing["items"]!.AsArray().Single(x => x!["kind"]!.GetValue<string>() == "Doris")!;
            var name = item["name"]!.GetValue<string>();
            Assert.Null(item["compressionMode"]);
            Assert.Equal(compression, item["compression"]!.GetValue<string>());

            // Saved credential edit: only timeout changes. Mode stays null and the explicit
            // algorithm remains byte-for-byte the legacy choice.
            await SaveDorisAsync(host, name, compression: null, mode: null, timeout: 77);
            var afterTimeout = await ReloadAsync(host);
            Assert.Null(afterTimeout.Doris.CompressionMode);
            Assert.Equal(Enum.Parse<CompressionKind>(compression), afterTimeout.Doris.Compression);
            Assert.Equal(77, afterTimeout.Doris.HttpTimeoutSeconds);
            var afterDisk = JsonNode.Parse(await File.ReadAllTextAsync(host.ConfigPath))!.AsObject();
            Assert.False(HasKeyCaseInsensitive(RawDoris(afterDisk, format), "CompressionMode"));
            AssertCustomPreserved(afterDisk, format);

            // Switching to a new local password (mode=local) is also a non-compression edit.
            var localListing = (await host.GetAsync("/api/database-connections")).AsObject();
            var local = new JsonObject
            {
                ["version"] = localListing["version"]!.GetValue<string>(),
                ["catalogVersion"] = localListing["catalogVersion"]!.GetValue<string>(),
                ["kind"] = "Doris", ["name"] = name, ["create"] = false, ["mode"] = "local",
                ["host"] = "doris.example", ["port"] = 9030, ["database"] = "ods", ["username"] = "writer",
                ["password"] = Secret + "-rotated", ["fe"] = "http://doris.example:8030", ["timeout"] = 77
            };
            var localResult = await host.PostAsync("/api/database-connections/save", local);
            Assert.True(localResult.Status == HttpStatusCode.OK, localResult.Text);
            var afterPassword = await ReloadAsync(host);
            Assert.Null(afterPassword.Doris.CompressionMode);
            Assert.Equal(Enum.Parse<CompressionKind>(compression), afterPassword.Doris.Compression);
            Assert.Equal(77, afterPassword.Doris.HttpTimeoutSeconds);
            var passwordDisk = JsonNode.Parse(await File.ReadAllTextAsync(host.ConfigPath))!.AsObject();
            Assert.False(HasKeyCaseInsensitive(RawDoris(passwordDisk, format), "CompressionMode"));
            AssertCustomPreserved(passwordDisk, format);

            var view = (await host.GetAsync("/api/database-connections")).AsObject();
            var viewed = view["items"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
            Assert.Null(viewed["compressionMode"]);
            Assert.Equal(compression, viewed["compression"]!.GetValue<string>());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AutoAndExplicitSelectionsRoundTripAcrossSaveReloadAndList(int format)
    {
        await using var host = await StartDorisAsync(format, "Zstd", mode: "Auto", custom: "keep-me");
        var item = (await host.GetAsync("/api/database-connections"))["items"]!.AsArray()
            .Single(x => x!["kind"]!.GetValue<string>() == "Doris")!;
        var name = item["name"]!.GetValue<string>();
        Assert.Equal("Auto", item["compressionMode"]!.GetValue<string>());
        Assert.Equal("Zstd", item["compression"]!.GetValue<string>());

        (string? Mode, string Compression, int Timeout)[] steps =
        [
            ("Explicit", "None", 41),
            ("Auto", "None", 42),
            ("Explicit", "Gzip", 43),
            ("Explicit", "Zstd", 44),
            ("Auto", "Zstd", 45),
            ("Explicit", "None", 46)
        ];
        foreach (var step in steps)
        {
            await SaveDorisAsync(host, name, step.Compression, step.Mode, step.Timeout);
            var cfg = await ReloadAsync(host);
            Assert.Equal(step.Mode == "Auto" ? CompressionSelectionMode.Auto : CompressionSelectionMode.Explicit,
                cfg.Doris.CompressionMode);
            Assert.Equal(Enum.Parse<CompressionKind>(step.Compression), cfg.Doris.Compression);
            Assert.Equal(step.Timeout, cfg.Doris.HttpTimeoutSeconds);
            Assert.True(Enum.IsDefined(cfg.Doris.Compression));

            var disk = JsonNode.Parse(await File.ReadAllTextAsync(host.ConfigPath))!.AsObject();
            var raw = RawDoris(disk, format);
            Assert.Equal(step.Mode, raw["CompressionMode"]!.GetValue<string>());
            Assert.Equal(step.Compression, raw["Compression"]!.GetValue<string>());
            AssertCustomPreserved(disk, format);

            var listed = (await host.GetAsync("/api/database-connections"))["items"]!.AsArray()
                .Single(x => x!["name"]!.GetValue<string>() == name)!;
            Assert.Equal(step.Mode, listed["compressionMode"]!.GetValue<string>());
            Assert.Equal(step.Compression, listed["compression"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(TargetReadinessState.Ready, "target_ready", null)]
    [InlineData(TargetReadinessState.SchemaMismatch, "target_columns_missing", "QTY")]
    public async Task CreateTargetRefusesExistingTableWithStructuredConflictAndNoCreate(
        TargetReadinessState state, string code, string? missing)
    {
        var sink = new ProbeDorisSink();
        sink.Facts.Enqueue(Facts(state, code, missing));
        await using var host = await StartTargetHostAsync(sink);
        var token = await CreationTokenAsync(host);
        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal("target_table_already_exists", body["code"]!.GetValue<string>());
        Assert.Equal("target_table_already_exists", body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("orders", body["table"]!.GetValue<string>());
        Assert.Equal("ods_orders", body["targetTable"]!.GetValue<string>());
        Assert.Equal("do_not_modify_existing_target", body["nextStepCode"]!.GetValue<string>());
        Assert.Equal("preflight.next.do_not_modify_existing_target", body["nextStepKey"]!.GetValue<string>());
        Assert.True(body["allowed"]!.GetValue<bool>() == false);
        Assert.True(body["checks"]!.AsArray().Any(check =>
            check!["code"]!.GetValue<string>() == "target_table_already_exists"));
        Assert.Equal(0, sink.Creates);
        Assert.Equal(1, sink.Probes);
    }

    [Fact]
    public async Task CreateTargetRejectsStaleApprovalTokenBeforeProbeOrCreate()
    {
        var sink = new ProbeDorisSink();
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        await using var host = await StartTargetHostAsync(sink);
        var stale = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = "stale-approval-token" });
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.Equal("config_version_conflict", stale.Body!["error"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);

        var token = await CreationTokenAsync(host);
        var unconfirmed = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = false, ["token"] = token });
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.Status);
        Assert.Equal("confirmation_required", unconfirmed.Body!["error"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);
    }

    [Fact]
    public async Task CreateTargetCreatesOnlyMissingTableThenReProbesToReady()
    {
        var sink = new ProbeDorisSink();
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        await using var host = await StartTargetHostAsync(sink);
        var token = await CreationTokenAsync(host);
        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.True(result.Status == HttpStatusCode.OK, result.Text);
        var body = result.Body!;
        Assert.True(body["ok"]!.GetValue<bool>());
        Assert.True(body["created"]!.GetValue<bool>());
        Assert.True(body["ready"]!.GetValue<bool>());
        Assert.Equal("Ready", body["state"]!.GetValue<string>());
        Assert.Equal("Ready", body["probeState"]!.GetValue<string>());
        Assert.Equal("target_ready", body["code"]!.GetValue<string>());
        Assert.Equal("orders", body["table"]!.GetValue<string>());
        Assert.Equal("ods_orders", body["targetTable"]!.GetValue<string>());
        Assert.NotNull(body["preflight"]);
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
        Assert.Contains("ods_orders", sink.LastDdl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateTargetDoesNotTreatSuccessfulDdlAsReadyWhenPostProbeStillMismatches()
    {
        var sink = new ProbeDorisSink();
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.SchemaMismatch, "target_columns_missing", "QTY"));
        await using var host = await StartTargetHostAsync(sink);
        var token = await CreationTokenAsync(host);
        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.True(result.Status == HttpStatusCode.OK, result.Text);
        var body = result.Body!;
        Assert.True(body["created"]!.GetValue<bool>());
        Assert.False(body["ready"]!.GetValue<bool>());
        Assert.Equal("SchemaMismatch", body["state"]!.GetValue<string>());
        Assert.Equal("target_columns_missing", body["code"]!.GetValue<string>());
        Assert.Equal("align_target_columns", body["nextStepCode"]!.GetValue<string>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
    }

    [Fact]
    public async Task OldPluginWithoutReadinessProbeNeverAuthorizesCreateTarget()
    {
        var sink = new CreateOnlyDorisSink();
        await using var host = await StartTargetHostAsync(sink);
        var token = await CreationTokenAsync(host);
        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        Assert.Equal("target_probe_not_supported", result.Body!["code"]!.GetValue<string>());
        Assert.Equal("upgrade_target_adapter_or_verify_manually",
            result.Body["nextStepCode"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
    }

    [Fact]
    public void CompressionAndPreflightHintsAreBilingualInSharedCatalog()
    {
        foreach (var key in new[]
                 {
                     "compression.mode.Auto", "compression.mode.Explicit", "compression.mode.Legacy",
                     "compression.reason.compression_explicit", "compression.reason.compression_auto_verified",
                     "compression.reason.compression_auto_unverified",
                     "preflight.code.target_table_already_exists", "preflight.next.do_not_modify_existing_target"
                 })
        {
            var zh = Messages.Get(AppLanguage.ZhCn, key);
            var en = Messages.Get(AppLanguage.EnUs, key);
            Assert.False(string.IsNullOrWhiteSpace(zh));
            Assert.False(string.IsNullOrWhiteSpace(en));
            Assert.NotEqual(key, zh);
            Assert.NotEqual(key, en);
            Assert.NotEqual(zh, en);
        }
    }

    [Fact]
    public async Task CreateTargetConflictCarriesBothLanguagesAndSharedCatalogText()
    {
        var sink = new ProbeDorisSink();
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        await using var host = await StartTargetHostAsync(sink);
        var token = await CreationTokenAsync(host);
        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });
        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var messages = result.Body!["failure"]!["messages"]!.AsObject();
        Assert.Equal(Messages.Get(AppLanguage.ZhCn, "preflight.code.target_table_already_exists"),
            messages["zh-CN"]!["reason"]!.GetValue<string>());
        Assert.Equal(Messages.Get(AppLanguage.EnUs, "preflight.code.target_table_already_exists"),
            messages["en-US"]!["reason"]!.GetValue<string>());
        Assert.Equal(Messages.Get(AppLanguage.ZhCn, "preflight.next.do_not_modify_existing_target"),
            messages["zh-CN"]!["nextStep"]!.GetValue<string>());
        Assert.Equal(Messages.Get(AppLanguage.EnUs, "preflight.next.do_not_modify_existing_target"),
            messages["en-US"]!["nextStep"]!.GetValue<string>());
        Assert.NotEqual(
            messages["zh-CN"]!["reason"]!.GetValue<string>(),
            messages["en-US"]!["reason"]!.GetValue<string>());
    }

    // ---------- helpers ---------------------------------------------------------------

    private static string NewDirectory() => Directory.CreateTempSubdirectory("lw-w207-host-").FullName;

    private string SaveDorisCredential()
    {
        var identity = new DorisSinkConfig
        {
            Database = "ods", QueryHost = "doris.example", QueryPort = 9030,
            FeHttpEndpoints = "http://doris.example:8030", Username = "writer"
        };
        return LocalCredentialStore.Save(LocalCredentialStore.Destination(identity), Secret,
            LocalCredentialStore.Owner(Project, "sink", "Doris"));
    }

    private async Task<W207Host> StartDorisAsync(int format, string compression, string? mode, string? custom)
    {
        var dir = NewDirectory();
        var statePath = Path.Combine(dir, "state.db");
        var path = Path.Combine(dir, "config.json");
        var passwordRef = SaveDorisCredential();
        var document = format == 1
            ? V1DorisDocument(statePath, passwordRef, compression, mode, custom)
            : V2DorisDocument(statePath, passwordRef, compression, mode, custom);
        await File.WriteAllTextAsync(path, document.ToJsonString());
        return await StartAsync(dir, path, [], new SyncEngineServiceTests.FakeDorisSink());
    }

    private static JsonObject V1DorisDocument(string statePath, string passwordRef, string compression,
        string? mode, string? custom)
    {
        var doris = new JsonObject
        {
            ["Database"] = "ods", ["QueryHost"] = "doris.example", ["QueryPort"] = 9030,
            ["FeHttpEndpoints"] = "http://doris.example:8030", ["Username"] = "writer",
            ["PasswordEnv"] = passwordRef, ["HttpTimeoutSeconds"] = 300, ["Compression"] = compression
        };
        if (mode is not null) doris["CompressionMode"] = mode;
        if (custom is not null) doris["CustomOption"] = custom;
        return new JsonObject
        {
            ["FormatVersion"] = 1, ["ProjectName"] = Project, ["StateDbPath"] = statePath,
            ["Doris"] = doris, ["Sources"] = new JsonObject(), ["Tables"] = new JsonArray()
        };
    }

    private static JsonObject V2DorisDocument(string statePath, string passwordRef, string compression,
        string? mode, string? custom)
    {
        var options = new JsonObject
        {
            ["Database"] = "ods", ["QueryHost"] = "doris.example", ["QueryPort"] = 9030,
            ["FeHttpEndpoints"] = "http://doris.example:8030", ["Username"] = "writer",
            ["PasswordEnv"] = passwordRef, ["HttpTimeoutSeconds"] = 300, ["Compression"] = compression
        };
        if (mode is not null) options["CompressionMode"] = mode;
        if (custom is not null) options["FutureOption"] = custom;
        return new JsonObject
        {
            ["FormatVersion"] = 2, ["ProjectName"] = Project, ["StateDbPath"] = statePath,
            ["Connections"] = new JsonObject
            {
                ["doris"] = new JsonObject
                {
                    ["Role"] = "sink", ["ProviderId"] = BuiltInIds.Doris, ["InstanceId"] = "w207-doris",
                    ["Options"] = options
                }
            },
            ["Pipelines"] = new JsonArray()
        };
    }

    private static async Task<W207Host> StartAsync(string directory, string configPath,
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
        return new W207Host(directory, configPath, store, app, client);
    }

    private static async Task<LetheWakeConfig> ReloadAsync(W207Host host) =>
        (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config;

    private static async Task SaveDorisAsync(W207Host host, string name, string? compression, string? mode,
        int timeout)
    {
        var listing = (await host.GetAsync("/api/database-connections")).AsObject();
        var body = new JsonObject
        {
            ["version"] = listing["version"]!.GetValue<string>(),
            ["catalogVersion"] = listing["catalogVersion"]!.GetValue<string>(),
            ["kind"] = "Doris", ["name"] = name, ["create"] = false, ["mode"] = "saved", ["timeout"] = timeout
        };
        if (compression is not null) body["compression"] = compression;
        if (mode is not null) body["compressionMode"] = mode;
        var result = await host.PostAsync("/api/database-connections/save", body);
        Assert.True(result.Status == HttpStatusCode.OK, result.Text);
    }

    private static JsonObject RawDoris(JsonObject disk, int format) => format == 1
        ? disk["Doris"]!.AsObject()
        : disk["Connections"]!["doris"]!["Options"]!.AsObject();

    private static bool HasKeyCaseInsensitive(JsonObject obj, string name) =>
        obj.Any(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static void AssertCustomPreserved(JsonObject disk, int format)
    {
        var raw = RawDoris(disk, format);
        if (format == 1)
        {
            Assert.Equal("keep-me", raw["CustomOption"]!.GetValue<string>());
        }
        else
        {
            Assert.Equal("keep-me", raw["FutureOption"]!.GetValue<string>());
        }
    }

    private static TargetReadinessFacts Facts(TargetReadinessState state, string code, string? missing = null) => new()
    {
        State = state,
        Code = code,
        EvidenceSource = "w207_target_probe",
        WritePrivilegeVerified = null,
        MissingColumns = missing is null ? Array.Empty<string>() : new[] { missing }
    };

    private static LetheWakeConfig TargetV1Config(string statePath) => new()
    {
        ProjectName = Project,
        StateDbPath = statePath,
        Doris = new DorisSinkConfig
        {
            Database = "ods", QueryHost = "doris.example", QueryPort = 9030,
            FeHttpEndpoints = "http://doris.example:8030", Username = "writer"
        },
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["ora"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, InstanceId = "w207-ora" }
        },
        Tables =
        [
            new TableSyncConfig
            {
                Name = "orders", PipelineId = "orders-pipe", SourceName = "ora", SourceTable = "ORDERS",
                TargetTable = "ods_orders",
                Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
                PrimaryKeys = ["ORDER_ID"], UpdateTimeColumn = "UPDATE_TIME"
            }
        ]
    };

    private async Task<W207Host> StartTargetHostAsync(IDorisSink sink)
    {
        var dir = NewDirectory();
        var statePath = Path.Combine(dir, "state.db");
        var path = Path.Combine(dir, "config.json");
        await File.WriteAllTextAsync(path, ConfigDocument.Serialize(TargetV1Config(statePath)));
        return await StartAsync(dir, path, [new SyncEngineServiceTests.FakeSourceAdapter()], sink);
    }

    private static async Task<string> CreationTokenAsync(W207Host host)
    {
        var describe = await host.GetAsync("/api/tables/orders/describe");
        var token = describe["creationToken"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token!;
    }

    private sealed class W207Host(string directory, string configPath, SqliteStateStore store,
        WebApplication app, HttpClient client) : IAsyncDisposable
    {
        private readonly string _directory = directory;
        internal string ConfigPath { get; } = configPath;
        internal SqliteStateStore Store { get; } = store;
        internal HttpClient Client { get; } = client;

        internal async Task<JsonNode> GetAsync(string path)
        {
            var response = await Client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode} {text}");
            return JsonNode.Parse(text)!;
        }

        internal async Task<(HttpStatusCode Status, JsonObject? Body, string Text)> PostAsync(string path, object body)
        {
            var response = await Client.PostAsJsonAsync(path, body);
            var text = await response.Content.ReadAsStringAsync();
            JsonObject? parsed = null;
            try { parsed = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject; }
            catch (System.Text.Json.JsonException) { }
            return (response.StatusCode, parsed, text);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            TestDatabase.Release(Path.Combine(_directory, "state.db"));
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class ProbeDorisSink : SyncEngineServiceTests.FakeDorisSink, ITargetReadinessProbe, IDestinationTableCreator
    {
        public Queue<TargetReadinessFacts> Facts { get; } = new();
        public int Probes { get; private set; }
        public int Creates { get; private set; }
        public string LastDdl { get; private set; } = string.Empty;

        public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(DorisSinkConfig sink, TableSyncConfig table,
            TableSchema? expectedSchema, CancellationToken ct)
        {
            Probes++;
            return Task.FromResult(Facts.Count > 0
                ? Facts.Dequeue()
                : new TargetReadinessFacts { State = TargetReadinessState.Unknown, Code = "target_probe_failed" });
        }

        public Task CreateMissingTableAsync(DorisSinkConfig config, SqlStatement generatedDefinition,
            CancellationToken ct)
        {
            Creates++;
            LastDdl = generatedDefinition.Sql;
            return Task.CompletedTask;
        }
    }

    private sealed class CreateOnlyDorisSink : SyncEngineServiceTests.FakeDorisSink, IDestinationTableCreator
    {
        public int Creates { get; private set; }

        public Task CreateMissingTableAsync(DorisSinkConfig config, SqlStatement generatedDefinition,
            CancellationToken ct)
        {
            Creates++;
            return Task.CompletedTask;
        }
    }
}
