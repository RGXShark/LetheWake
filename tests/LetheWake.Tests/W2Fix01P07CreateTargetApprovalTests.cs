using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2 Fix01-07: the guarded target-creation approval must be checked inside the already held
/// target lock against the frozen binding, the recovery ledger (same mapping and other mappings
/// on the same physical target), the target readiness facts, the configuration version, the DDL
/// digest and a server-controlled expiry. The token can be consumed only once, even when the DDL
/// call fails or its result is ambiguous. These tests are authored statically for 08 to execute.
/// </summary>
[Collection("Isolated credential home")]
public sealed class W2Fix01P07CreateTargetApprovalTests : IDisposable
{
    private const string HomeEnv = "LETHEWAKE_CREDENTIAL_HOME";
    private const string Project = "w2fix01p07";
    private static readonly DateTimeOffset s_clockStart = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
    private readonly string? _beforeHome = Environment.GetEnvironmentVariable(HomeEnv);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("lw-w2p07-home-");

    public W2Fix01P07CreateTargetApprovalTests() => Environment.SetEnvironmentVariable(HomeEnv, _home.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HomeEnv, _beforeHome);
        try
        {
            _home.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Server-side expiry: the token carries the controlled-clock expiry and is refused afterwards.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task IssuedTokenCarriesControlledExpiryAndIsRejectedAfterClockAdvance()
    {
        var clock = new P07Clock(s_clockStart);
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, clock);

        var describe = await host.GetAsync("/api/tables/orders/describe");
        var token = describe["creationToken"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(64, token!.Length);
        var expiresText = describe["creationTokenExpiresAtUtc"]!.GetValue<string>();
        Assert.Equal(s_clockStart.AddMinutes(5), DateTimeOffset.Parse(expiresText,
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        Assert.Equal(s_clockStart.AddMinutes(5).UtcDateTime.ToString("O", CultureInfo.InvariantCulture), expiresText);
        // Describe only issues metadata and a token; it never probes or creates a target.
        Assert.Equal(0, sink.Probes);
        Assert.Equal(0, sink.Creates);

        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, expired.Status);
        var body = expired.Body!;
        Assert.Equal("creation_token_expired", body["code"]!.GetValue<string>());
        Assert.Equal("creation_token_expired", body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("refresh_describe_and_reconfirm_create_target", body["nextStepCode"]!.GetValue<string>());
        Assert.Equal("preflight.next.refresh_describe_and_reconfirm_create_target",
            body["nextStepKey"]!.GetValue<string>());
        Assert.Equal("creation_token_expired", body["failure"]!["code"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);
    }

    [Fact]
    public async Task TokenStillCreatesJustBeforeExpiryBoundary()
    {
        var clock = new P07Clock(s_clockStart);
        var sink = new P07Sink();
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        await using var host = await StartHostAsync(sink, clock);
        var token = await CreationTokenAsync(host);

        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.True(result.Status == HttpStatusCode.OK, result.Text);
        Assert.True(result.Body!["created"]!.GetValue<bool>());
        Assert.True(result.Body!["ready"]!.GetValue<bool>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
    }

    // ---------------------------------------------------------------------------------------------
    // Recovery ledger inside the creation gate: same mapping and cross-mapping same target.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task PendingBatchForSameMappingBlocksCreateAndKeepsTheOldLabel()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));
        var identity = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single()).Identity;
        var token = await CreationTokenAsync(host);
        await host.Store.InitializeAsync(default);
        await host.Store.RecordBatchAsync(identity, PendingBatch("lw_p07_same_pending"), default);
        Assert.Single(await host.Store.GetOpenBatchesAsync(identity, default));
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));

        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, body["code"]!.GetValue<string>());
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("orders", body["table"]!.GetValue<string>());
        Assert.Equal("ods_orders", body["targetTable"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        var old = Assert.Single(await host.Store.GetOpenBatchesAsync(identity, default));
        Assert.Equal("lw_p07_same_pending", old.Label);
        Assert.Equal(BatchStage.Dispatched, old.Stage);
        Assert.Equal(string.Empty, sink.LastDdl);
    }

    [Fact]
    public async Task OpenBatchForAnotherMappingOnTheSameTargetBlocksCreateAndKeepsTheLabel()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));
        var plan = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single());
        var token = await CreationTokenAsync(host);
        var otherMapping = plan.Identity with { PipelineId = "other-orders-pipe", MappingHash = "other-orders-mapping" };
        Assert.Equal(plan.TargetKey, otherMapping.TargetKey);
        Assert.NotEqual(plan.PipelineId, otherMapping.PipelineId);
        await host.Store.InitializeAsync(default);
        await host.Store.RecordBatchAsync(otherMapping, PendingBatch("lw_p07_cross_pending"), default);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));

        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, body["code"]!.GetValue<string>());
        Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        var old = Assert.Single(await host.Store.GetOpenBatchesAsync(otherMapping, default));
        Assert.Equal("lw_p07_cross_pending", old.Label);
        Assert.Equal(BatchStage.Dispatched, old.Stage);
        Assert.Equal(string.Empty, sink.LastDdl);
    }

    [Fact]
    public async Task OpenBatchOnADifferentPhysicalTargetDoesNotBlockCreate()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart), twoTables: true);
        var orders = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single(t => t.Name == "orders"));
        var other = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single(t => t.Name == "customers"));
        Assert.NotEqual(orders.TargetKey, other.TargetKey);
        var token = await CreationTokenAsync(host, "orders");
        await host.Store.InitializeAsync(default);
        await host.Store.RecordBatchAsync(other.Identity, PendingBatch("lw_p07_other_target_pending"), default);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));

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
        Assert.DoesNotContain("ods_customers", sink.LastDdl, StringComparison.Ordinal);
        var old = Assert.Single(await host.Store.GetOpenBatchesAsync(other.Identity, default));
        Assert.Equal("lw_p07_other_target_pending", old.Label);
        Assert.Equal(BatchStage.Dispatched, old.Stage);
    }

    // ---------------------------------------------------------------------------------------------
    // Replay, wrong target and stale configuration version.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReplayingTheSameTokenAfterASuccessfulCreateIsRejectedWithoutAnotherCreate()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));
        var token = await CreationTokenAsync(host);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        var request = new JsonObject { ["confirmed"] = true, ["token"] = token };

        var first = await host.PostAsync("/api/tables/orders/create-target", request);
        Assert.True(first.Status == HttpStatusCode.OK, first.Text);
        Assert.True(first.Body!["created"]!.GetValue<bool>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);

        var replay = await host.PostAsync("/api/tables/orders/create-target", request);
        Assert.Equal(HttpStatusCode.Conflict, replay.Status);
        var body = replay.Body!;
        Assert.Equal("creation_token_replayed", body["code"]!.GetValue<string>());
        Assert.Equal("creation_token_replayed", body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("creation_token_replayed", body["failure"]!["code"]!.GetValue<string>());
        Assert.Equal("orders", body["table"]!.GetValue<string>());
        Assert.Equal("ods_orders", body["targetTable"]!.GetValue<string>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
    }

    [Fact]
    public async Task ATokenIssuedForAnotherTableIsATargetMismatchAndNeverProbesOrCreates()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart), twoTables: true);
        var ordersToken = await CreationTokenAsync(host, "orders");

        var result = await host.PostAsync("/api/tables/customers/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = ordersToken });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal("creation_target_mismatch", body["code"]!.GetValue<string>());
        Assert.Equal("creation_target_mismatch", body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("customers", body["table"]!.GetValue<string>());
        Assert.Equal("ods_customers", body["targetTable"]!.GetValue<string>());
        Assert.Equal("refresh_describe_and_reconfirm_create_target", body["nextStepCode"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);
    }

    [Fact]
    public async Task ChangingTheConfigurationVersionMakesTheOldTokenAConfigConflict()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));
        var token = await CreationTokenAsync(host);
        var before = (await host.GetAsync("/api/overview"))["configVersion"]!.GetValue<string>();

        var disk = JsonNode.Parse(await File.ReadAllTextAsync(host.ConfigPath))!.AsObject();
        disk["Tables"]![0]!.AsObject()["LookbackSeconds"] = 33;
        var saved = await host.PutAsync("/api/tables/orders", disk["Tables"]![0]!);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Text);
        var after = (await host.GetAsync("/api/overview"))["configVersion"]!.GetValue<string>();
        Assert.NotEqual(before, after);

        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal("config_version_conflict", body["code"]!.GetValue<string>());
        Assert.Equal("config_version_conflict", body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);
    }

    // ---------------------------------------------------------------------------------------------
    // Existing targets, unknown/missing tokens and the consumed-before-DDL invariant.
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(TargetReadinessState.Ready, "target_ready", null)]
    [InlineData(TargetReadinessState.SchemaMismatch, "target_columns_missing", "QTY")]
    public async Task ExistingTargetOfAnyReadinessIsRefusedWithNoCreate(TargetReadinessState state, string code,
        string? missing)
    {
        var sink = new P07Sink();
        sink.Facts.Enqueue(Facts(state, code, missing));
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));
        var token = await CreationTokenAsync(host);

        var result = await host.PostAsync("/api/tables/orders/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal("target_table_already_exists", body["code"]!.GetValue<string>());
        Assert.Equal("target_table_already_exists", body["error"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("do_not_modify_existing_target", body["nextStepCode"]!.GetValue<string>());
        Assert.Equal("preflight.next.do_not_modify_existing_target", body["nextStepKey"]!.GetValue<string>());
        Assert.True(body["allowed"]!.GetValue<bool>() == false);
        Assert.Equal(0, sink.Creates);
        Assert.Equal(1, sink.Probes);
    }

    [Fact]
    public async Task UnknownOrMissingTokenUsesThePreciseCodeAndTheLegacyErrorVocabulary()
    {
        var sink = new P07Sink();
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));

        foreach (var body in new[]
                 {
                     new JsonObject { ["confirmed"] = true, ["token"] = "stale-approval-token" },
                     new JsonObject { ["confirmed"] = true, ["token"] = "" }
                 })
        {
            var result = await host.PostAsync("/api/tables/orders/create-target", body);
            Assert.Equal(HttpStatusCode.Conflict, result.Status);
            var parsed = result.Body!;
            Assert.Equal("creation_token_invalid", parsed["code"]!.GetValue<string>());
            // W207's immutable legacy assertion reads error for an unknown token. The precise
            // machine code is carried by code and failure.code without weakening that assertion.
            Assert.Equal("config_version_conflict", parsed["error"]!.GetValue<string>());
            Assert.Equal("Blocked", parsed["verdict"]!.GetValue<string>());
            Assert.Equal("creation_token_invalid", parsed["failure"]!["code"]!.GetValue<string>());
            Assert.Equal("preflight.code.creation_token_invalid", parsed["reasonKey"]!.GetValue<string>());
            Assert.Equal("refresh_describe_and_reconfirm_create_target", parsed["nextStepCode"]!.GetValue<string>());
            Assert.Equal(0, sink.Creates);
            Assert.Equal(0, sink.Probes);
        }
    }

    [Fact]
    public async Task FailedDdlAttemptStillConsumesTheTokenAndAReplayCannotBlindlyCreateAgain()
    {
        var sink = new P07Sink { ThrowOnCreate = true };
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        await using var host = await StartHostAsync(sink, new P07Clock(s_clockStart));
        var token = await CreationTokenAsync(host);
        var request = new JsonObject { ["confirmed"] = true, ["token"] = token };

        var first = await host.PostAsync("/api/tables/orders/create-target", request);
        Assert.Equal(HttpStatusCode.Conflict, first.Status);
        Assert.Equal(1, sink.Creates);
        Assert.Equal(1, sink.Probes);

        var replay = await host.PostAsync("/api/tables/orders/create-target", request);
        Assert.Equal(HttpStatusCode.Conflict, replay.Status);
        Assert.Equal("creation_token_replayed", replay.Body!["code"]!.GetValue<string>());
        Assert.Equal("creation_token_replayed", replay.Body!["error"]!.GetValue<string>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(1, sink.Probes);
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers.
    // ---------------------------------------------------------------------------------------------

    private static TargetReadinessFacts Facts(TargetReadinessState state, string code, string? missing = null) => new()
    {
        State = state,
        Code = code,
        EvidenceSource = "w2p07_target_probe",
        WritePrivilegeVerified = null,
        MissingColumns = missing is null ? Array.Empty<string>() : new[] { missing }
    };

    private static TransferBatch PendingBatch(string label) =>
        new(label, "run-w2p07", SyncMode.Full, "split-1", 0, "digest", 20, null, null, BatchStage.Dispatched);

    private static TableSyncConfig Table(string name, string pipelineId, string targetTable) => new()
    {
        Name = name,
        PipelineId = pipelineId,
        SourceName = "ora",
        SourceTable = "ORDERS",
        TargetTable = targetTable,
        Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
        PrimaryKeys = ["ORDER_ID"],
        UpdateTimeColumn = "UPDATE_TIME"
    };

    private static LetheWakeConfig TargetConfig(string statePath, bool twoTables = false)
    {
        var tables = new List<TableSyncConfig> { Table("orders", "orders-pipe", "ods_orders") };
        if (twoTables)
        {
            tables.Add(Table("customers", "customers-pipe", "ods_customers"));
        }

        return new LetheWakeConfig
        {
            ProjectName = Project,
            StateDbPath = statePath,
            Doris = new DorisSinkConfig
            {
                Database = "ods",
                QueryHost = "doris.example",
                QueryPort = 9030,
                FeHttpEndpoints = "http://doris.example:8030",
                Username = "writer"
            },
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["ora"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, InstanceId = "w2p07-ora" }
            },
            Tables = tables
        };
    }

    private async Task<P07Host> StartHostAsync(P07Sink sink, P07Clock clock, bool twoTables = false)
    {
        var dir = Directory.CreateTempSubdirectory("lw-w2p07-host-").FullName;
        var statePath = Path.Combine(dir, "state.db");
        var configPath = Path.Combine(dir, "config.json");
        await File.WriteAllTextAsync(configPath, ConfigDocument.Serialize(TargetConfig(statePath, twoTables)));
        var cfg = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var store = new SqliteStateStore(cfg.StateDbPath);
        var adapters = new ISourceAdapter[] { new SyncEngineServiceTests.FakeSourceAdapter() };
        var registry = ConnectorRegistry.Create(adapters, sink);
        var engine = new SyncEngineService(registry, store);
        var app = LetheWakeWebApp.Create(registry,
            ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
            cfg, engine, store, adapters.Select(a => a.Kind.ToString()).ToArray(), adapters, sink,
            configFilePath: configPath, timeProvider: clock,
            creationTokenLifetime: TimeSpan.FromMinutes(5));
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        return new P07Host(dir, statePath, configPath, cfg, store, app, client);
    }

    private static async Task<string> CreationTokenAsync(P07Host host, string table = "orders")
    {
        var describe = await host.GetAsync($"/api/tables/{table}/describe");
        var token = describe["creationToken"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.False(string.IsNullOrWhiteSpace(describe["creationTokenExpiresAtUtc"]?.GetValue<string>()));
        return token!;
    }

    private sealed class P07Sink : SyncEngineServiceTests.FakeDorisSink, ITargetReadinessProbe, IDestinationTableCreator
    {
        public Queue<TargetReadinessFacts> Facts { get; } = new();
        public int Probes { get; private set; }
        public int Creates { get; private set; }
        public string LastDdl { get; private set; } = string.Empty;
        public bool ThrowOnCreate { get; init; }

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
            if (ThrowOnCreate)
            {
                throw new InvalidOperationException("simulated_create_target_failure");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class P07Host(string directory, string statePath, string configPath, LetheWakeConfig configuration,
        SqliteStateStore store, WebApplication app, HttpClient client) : IAsyncDisposable
    {
        private readonly string _directory = directory;
        internal string StatePath { get; } = statePath;
        internal string ConfigPath { get; } = configPath;
        internal LetheWakeConfig Configuration { get; } = configuration;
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
            try
            {
                parsed = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
            }

            return (response.StatusCode, parsed, text);
        }

        internal async Task<(HttpStatusCode Status, JsonObject? Body, string Text)> PutAsync(string path, object body)
        {
            var response = await Client.PutAsJsonAsync(path, body);
            var text = await response.Content.ReadAsStringAsync();
            JsonObject? parsed = null;
            try
            {
                parsed = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
            }

            return (response.StatusCode, parsed, text);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            TestDatabase.Release(StatePath);
            try
            {
                Directory.Delete(_directory, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

/// <summary>Deterministic injected clock for the server-side creation-token lifetime.</summary>
internal sealed class P07Clock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
