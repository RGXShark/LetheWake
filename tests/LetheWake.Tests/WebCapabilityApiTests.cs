using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>Real loopback HTTP and SQLite. Static planning must never open a connector.</summary>
public sealed class WebCapabilityApiTests
{
    [Fact]
    public async Task CancellingAPluginTaskClosesItsSessionWithoutAdvancingState()
    {
        await using var host = await Fixture.CreateAsync();
        host.Source.WaitForCancel = true;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var response = await host.Client.PostAsJsonAsync("/api/tasks/run",
            new { action = "sync-full", tableName = "orders" }, limit.Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<WebTaskSnapshot>(limit.Token);
        Assert.NotNull(job);
        await host.Source.Entered.Task.WaitAsync(limit.Token);
        var cancel = await host.Client.PostAsync($"/api/tasks/{job.TaskId}/cancel", null, limit.Token);
        Assert.True(cancel.IsSuccessStatusCode);
        await host.Source.Closed.Task.WaitAsync(limit.Token);
        WebTaskSnapshot latest;
        do
        {
            await Task.Delay(25, limit.Token);
            latest = Assert.Single((await host.Client.GetFromJsonAsync<WebTaskSnapshot[]>("/api/tasks", limit.Token))!);
        } while (latest.Status == "Running");
        Assert.Equal("Cancelled", latest.Status);
        Assert.Equal(job.CatalogVersion, latest.CatalogVersion);
        var config = (await HostConfiguration.ReadAsync(host.Path, limit.Token)).Config;
        var identity = TablePlan.Create(config, config.Tables.Single()).Identity;
        Assert.Null(await host.Store.GetCheckpointAsync(identity, limit.Token));
        Assert.Empty(await host.Store.GetOpenBatchesAsync(identity, limit.Token));
        await using var lease = await host.Store.TryAcquireTableLockAsync("target", identity.TargetKey, limit.Token);
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task ExtendedPipelinesRequireExplicitNegotiationBeforeListingOrRunning()
    {
        await using var host = await Fixture.CreateAsync();
        var original = await File.ReadAllTextAsync(host.Path);
        var client = host.Client;
        client.DefaultRequestHeaders.Clear();
        foreach (var response in new[]
        {
            await client.GetAsync("/api/tables"),
            await client.PostAsync("/api/tables/orders/sync-full", null),
            await client.PostAsJsonAsync("/api/tasks/run", new { action = "sync-full", tableName = "orders" }),
            await client.PostAsJsonAsync("/api/tasks/run", new { action = "sync-inc" }),
            await client.PostAsync("/api/check", null)
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("config_v2_required", await response.Content.ReadAsStringAsync());
        }
        Assert.Empty((await host.Get("/api/tasks")).AsArray());
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.lethewake.v2+json");
        Assert.Single((await host.Get("/api/tables")).AsArray());
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-LetheWake-Format", "2");
        Assert.Single((await host.Get("/api/tables")).AsArray());
        Assert.Equal(original, await File.ReadAllTextAsync(host.Path));
        Assert.Equal(0, host.Source.Opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyClientCanStillReadAndDescribeBuiltInV2Resources(bool mixed)
    {
        await using var host = await Fixture.CreateAsync(withBuiltIns: true, mixed: mixed);
        host.Client.DefaultRequestHeaders.Clear();
        if (mixed)
        {
            Assert.Equal(HttpStatusCode.Conflict, (await host.Client.GetAsync("/api/tables")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await host.Client.GetAsync("/api/tables/orders/describe")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync("/api/tasks/run",
                new { action = "sync-full" })).StatusCode);
        }
        else Assert.Single((await host.Get("/api/tables")).AsArray());
        var result = await host.Get("/api/tables/local/describe");
        Assert.NotNull(result["dorisDdl"]);
        Assert.Equal(0, host.Source.Opens);
    }

    [Theory]
    [InlineData("example.absent", 1)]
    [InlineData("example.input", 99)]
    public async Task MissingOrIncompatibleProviderCannotRunThroughNegotiatedEndpoints(string provider, int version)
    {
        await using var host = await Fixture.CreateAsync(provider, version);
        var table = (await host.Get("/api/tables"))[0]!;
        Assert.True(table["readOnly"]!.GetValue<bool>());
        Assert.False(table["planValid"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsync("/api/tables/orders/sync-full", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync("/api/tasks/run",
            new { action = "sync-inc", tableName = "orders" })).StatusCode);
        Assert.Empty((await host.Get("/api/tasks")).AsArray());
        Assert.Equal(0, host.Source.Opens);
    }

    [Fact]
    public async Task NewApiRejectsStaleAndLegacyEditorsAndPreservesUnknownOptions()
    {
        await using var host = await Fixture.CreateAsync();
        var catalog = await host.Get("/api/plugins");
        var descriptor = await host.Get("/api/plugins/source/example.input");
        Assert.Equal("source", descriptor["descriptor"]!["role"]!.GetValue<string>());
        string visible = (await host.Get("/api/v2/connections")).ToJsonString();
        Assert.DoesNotContain("future-sensitive-value", visible);
        Assert.Contains("SAMPLE_TOKEN", visible);
        Assert.DoesNotContain("future-sensitive-value", (await host.Get("/api/config/sanitized")).ToJsonString());
        var edit = new { options = new { Path = "next.ndjson" } };
        const string route = "/api/v2/connections/input";
        var missing = await host.Client.PutAsJsonAsync(route, edit);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        var old = await host.Client.DeleteAsync("/api/tables/orders");
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        host.UseVersion(catalog, "wrong");
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(route, edit)).StatusCode);
        host.UseVersion(catalog);
        var invalid = await host.Client.PutAsJsonAsync(route, new { options = new { Password = "must-not-appear" } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.DoesNotContain("must-not-appear", await invalid.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(route,
            new { options = new { TokenEnv = "not a reference!" } })).StatusCode);
        await Success(await host.Client.PutAsJsonAsync(route, edit));
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(route, edit)).StatusCode);
        var saved = await host.Saved();
        var options = saved["Connections"]!["input"]!["Options"]!;
        Assert.Equal("future-sensitive-value", options["UnknownFutureField"]!.GetValue<string>());
        Assert.Equal("next.ndjson", options["Path"]!.GetValue<string>());
        Assert.Equal("SAMPLE_TOKEN", options["TokenEnv"]!.GetValue<string>());
        Assert.Equal(25, saved["Future"]!["v"]!.GetValue<int>());
        Assert.Equal(0, host.Source.Opens);
    }

    [Fact]
    public async Task ValidateHasNoSideEffectsAndBothExecutionRoutesRejectUnsupportedActions()
    {
        await using var host = await Fixture.CreateAsync();
        var initial = await File.ReadAllTextAsync(host.Path);
        var validation = await host.Client.PostAsJsonAsync("/api/plans/validate",
            new { pipelineId = "pipe", changes = new { targetTable = "changed" } });
        await Success(validation);
        var plan = (await validation.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(plan["mappingChanged"]!.GetValue<bool>());
        Assert.Equal(initial, await File.ReadAllTextAsync(host.Path));
        var direct = await host.Client.PostAsync("/api/tables/orders/inspect?heal=true", null);
        Assert.Equal(HttpStatusCode.Conflict, direct.StatusCode);
        Assert.Contains("plugin_capability_unsupported", await direct.Content.ReadAsStringAsync());
        foreach (var action in new[] { "inspect-readonly", "inspect-heal", "heal-partition", "refresh-mv" })
        {
            var queued = await host.Client.PostAsJsonAsync("/api/tasks/run", new { action, tableName = "orders" });
            Assert.Equal(HttpStatusCode.Conflict, queued.StatusCode);
        }
        Assert.Empty((await host.Get("/api/tasks")).AsArray());
        Assert.Equal(0, host.Source.Opens);
        Assert.Null((await host.Get("/api/overview"))["dorisDatabase"]);
    }

    [Fact]
    public async Task PipelineCrudRetainsIdentityAndDeniesPendingRemapsEvenAfterRename()
    {
        await using var host = await Fixture.CreateAsync();
        host.UseVersion(await host.Get("/api/plugins"));
        const string route = "/api/v2/pipelines/pipe";
        await Success(await host.Client.PutAsJsonAsync(route, new { name = "renamed", parallelism = 2 }));
        var saved = (await host.Saved())["Pipelines"]![0]!;
        Assert.Equal("pipe", saved["PipelineId"]!.GetValue<string>());
        Assert.Equal("renamed", saved["Name"]!.GetValue<string>());
        Assert.Equal("9223372036854775807", saved["InitialSequence"]!.GetValue<string>());
        Assert.True(saved["FutureFlag"]!.GetValue<bool>());
        var config = (await HostConfiguration.ReadAsync(host.Path, default)).Config;
        var identity = TablePlan.Create(config, config.Tables.Single()).Identity;
        await host.Store.InitializeAsync(default);
        var manual = new PendingOperation("original", OperationKind.Script, "load", OperationState.Manual);
        await host.Store.SaveOperationAsync(identity, manual, default);
        await host.Store.SaveOperationAsync(identity with { MappingHash = "orphan", PipelineId = "deleted" },
            manual with { Id = "orphan_op" }, default);
        var open = await host.Get("/api/recovery/open");
        Assert.Equal(2, open["items"]!.AsArray().Count);
        host.UseVersion(await host.Get("/api/plugins"));
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(route, new { targetTable = "other" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync(route)).StatusCode);
        Assert.Equal("result", (await host.Saved())["Pipelines"]![0]!["TargetTable"]!.GetValue<string>());
        Assert.Single(await host.Store.GetPendingAsync(identity, default));
        Assert.Equal(0, host.Source.Opens);
    }

    [Fact]
    public async Task MissingProviderIsReadOnlyAndHealthyResourcesRemainEditable()
    {
        await using var host = await Fixture.CreateAsync();
        host.UseVersion(await host.Get("/api/plugins"));
        var missing = await host.Get("/api/v2/connections/uninstalled");
        var item = missing["items"]![0]!;
        Assert.True(item["readOnly"]!.GetValue<bool>());
        Assert.Equal("plugin_missing", item["reasonCode"]!.GetValue<string>());
        Assert.Empty(item["options"]!.AsObject());
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync("/api/v2/connections/uninstalled")).StatusCode);
        await Success(await host.Client.PostAsJsonAsync("/api/v2/connections", new { name = "new", role = "source",
            providerId = "example.input", instanceId = "another", options = new { Path = "new.ndjson" } }));
        host.UseVersion(await host.Get("/api/plugins"));
        await Success(await host.Client.PostAsJsonAsync("/api/v2/pipelines", new { pipelineId = "new-pipe", name = "new",
            source = "new", sourceTable = "orders", target = "output", targetTable = "other", strategy = "orderedSequence",
            primaryKeys = new[] { "id" }, transforms = new[] { new { providerId = "lethewake.rename", options = new { column = "a", to = "b" } } } }));
        host.UseVersion(await host.Get("/api/plugins"));
        await Success(await host.Client.DeleteAsync("/api/v2/pipelines/new-pipe"));
        host.UseVersion(await host.Get("/api/plugins"));
        await Success(await host.Client.DeleteAsync("/api/v2/connections/new"));
        Assert.Equal("preserved", (await host.Saved())["Connections"]!["uninstalled"]!["Options"]!["Opaque"]!.GetValue<string>());
    }

    private static async Task Success(HttpResponseMessage response) =>
        Assert.True(response.IsSuccessStatusCode, response.StatusCode + " " + await response.Content.ReadAsStringAsync());

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("web-plugins-").FullName;
        private WebApplication _app = null!;
        internal string Path => System.IO.Path.Combine(_directory, "config.json");
        internal HttpClient Client { get; private set; } = null!;
        internal SqliteStateStore Store { get; private set; } = null!;
        internal Source Source { get; } = new();

        internal static async Task<Fixture> CreateAsync(string provider = "example.input", int optionsVersion = 1,
            bool withBuiltIns = false, bool mixed = false)
        {
            var f = new Fixture();
            await File.WriteAllTextAsync(f.Path, """
            {
              "FormatVersion": 2, "ProjectName":"http-tests", "StateDbPath":"state.db", "Future":{"v":25},
              "Connections": {
                "input": { "Role":"source","ProviderId":"example.input","InstanceId":"input-01",
                  "Options":{"Path":"input.ndjson","TokenEnv":"SAMPLE_TOKEN","UnknownFutureField":"future-sensitive-value"} },
                "output": { "Role":"sink","ProviderId":"example.output","InstanceId":"output-01","Options":{} },
                "uninstalled": { "Role":"sink","ProviderId":"example.missing","InstanceId":"output-02","Options":{"Opaque":"preserved"} }
              },
              "Pipelines":[{"PipelineId":"pipe","Name":"orders","Source":"input","SourceTable":"orders",
                "Target":"output","TargetTable":"result","PrimaryKeys":["id"],"Strategy":"orderedSequence",
                "InitialSequence":"9223372036854775807","FutureFlag":true}]
            }
            """);
            var settings = (await f.Saved()).AsObject();
            settings["Connections"]!["input"]!["ProviderId"] = provider;
            settings["Connections"]!["input"]!["OptionsVersion"] = optionsVersion;
            if (withBuiltIns)
            {
                if (!mixed)
                {
                    settings["Connections"]!.AsObject().Clear();
                    settings["Pipelines"]!.AsArray().Clear();
                }
                settings["Connections"]!["oracle"] = JsonNode.Parse("""
                    {"Role":"source","ProviderId":"lethewake.oracle","InstanceId":"offline","Options":{}}
                    """);
                settings["Connections"]!["doris"] = JsonNode.Parse("""
                    {"Role":"sink","ProviderId":"lethewake.doris","InstanceId":"offline","Options":{"Database":"fixture"}}
                    """);
                settings["Pipelines"]!.AsArray().Add(JsonNode.Parse("""
                    {"PipelineId":"v1","Name":"local","Source":"oracle","SourceTable":"ORDERS","Target":"doris",
                     "TargetTable":"ods_orders","Strategy":"UpdateTime","UpdateTimeColumn":"UPDATE_TIME","PrimaryKeys":["ORDER_ID"]}
                    """));
            }
            await File.WriteAllTextAsync(f.Path, settings.ToJsonString());
            var cfg = (await HostConfiguration.ReadAsync(f.Path, default)).Config;
            f.Store = new SqliteStateStore(cfg.StateDbPath);
            var registry = ConnectorRegistry.Create(withBuiltIns ? [new SyncEngineServiceTests.FakeSourceAdapter()] : [],
                withBuiltIns ? new SyncEngineServiceTests.FakeDorisSink() : null, new FakeCatalog(f.Source));
            var engine = new SyncEngineService(registry, f.Store);
            f._app = LetheWakeWebApp.Create(registry,
                ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
                cfg, engine, f.Store, [], configFilePath: f.Path);
            await f._app.StartAsync();
            f.Client = new HttpClient { BaseAddress = new Uri(f._app.Urls.First()) };
            f.Client.DefaultRequestHeaders.Add("X-LetheWake-Format", "2");
            return f;
        }

        internal async Task<JsonNode> Saved() => JsonNode.Parse(await File.ReadAllTextAsync(Path))!;
        internal async Task<JsonNode> Get(string path) => (await Client.GetFromJsonAsync<JsonNode>(path))!;
        internal void UseVersion(JsonNode versions, string? catalog = null)
        {
            Client.DefaultRequestHeaders.Clear();
            Client.DefaultRequestHeaders.Add("X-LetheWake-Format", "2");
            Client.DefaultRequestHeaders.Add("If-Match", "\"" + versions["configVersion"]!.GetValue<string>() + "\"");
            Client.DefaultRequestHeaders.Add("X-Catalog-Version", catalog ?? versions["catalogVersion"]!.GetValue<string>());
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            TestDatabase.Release(System.IO.Path.Combine(_directory, "state.db"));
            Directory.Delete(_directory, true);
        }
    }

    private sealed class FakeCatalog(Source source) : IConnectorRegistry
    {
        public string CatalogVersion => "test";
        public IReadOnlyList<PluginDiagnostic> Diagnostics => [];
        public IReadOnlyList<PluginEntry> Entries { get; } =
            [new(source, "package", "1.0.0", "source-hash"), new(new Sink(), "package", "1.0.0", "sink-hash")];
        public void Dispose() { }
    }

    private sealed class Source : ISourceConnector, ISourceSession
    {
        public bool WaitForCancel { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TableSchema> DescribeAsync(string table, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }
        public ValueTask DisposeAsync() { Closed.TrySetResult(); return ValueTask.CompletedTask; }
        public Task TestConnectionAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> CaptureAsync(string table, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SourceItem> ReadAsync(string table, SourceRange range, CancellationToken ct) =>
            throw new NotSupportedException();

        public int Opens { get; private set; }
        public ProviderDescriptor Descriptor { get; } = new("example.input", "source", 1, 1,
            ["describe", "preview", "orderedSequence", "appendOnly", "full"],
            [new("Path", "path", "路径", "Path", true), new("TokenEnv", "env", "环境变量", "Environment")]);
        public ISourceSession Open(PluginConnection connection)
        {
            Opens++;
            if (WaitForCancel) return this;
            throw new InvalidOperationException("must_not_open");
        }
    }

    private sealed class Sink : ISinkConnector
    {
        public ProviderDescriptor Descriptor { get; } = new("example.output", "sink", 1, 1, ["write", "verify"], []);
        public IWriteSession Open(PluginConnection connection) => throw new InvalidOperationException("must_not_open");
    }
}
