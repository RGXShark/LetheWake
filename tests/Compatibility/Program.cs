using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Probe = LetheWake.RecoveryProbe.Program;

// Only APIs available in the frozen build may be referenced here. The integration
// script replaces implementation DLLs between invocations without recompiling this client.
var work = Path.GetFullPath(args[0]);
var action = args[1];
var configPath = Path.Combine(work, "v1.json");
if (action == "api")
{
    var binding = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    var exports = new[] { typeof(IStateStore), typeof(SyncEngineService), typeof(SqliteStateStore), typeof(LetheWakeWebApp) }
        .SelectMany(t => t.Assembly.GetExportedTypes())
        .SelectMany(t => t.GetMembers(binding)
            .Where(m => m is MethodBase or FieldInfo or PropertyInfo or EventInfo)
            .Select(m => $"{t.FullName} {m.MemberType} {m}").Append(t.FullName!))
        .Order(StringComparer.Ordinal).ToArray();
    File.WriteAllLines(Path.Combine(work, args[2] + "-api.txt"), exports);
    Console.WriteLine(exports.Length);
    return;
}

var native = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native");
var library = OperatingSystem.IsWindows() ? "e_sqlite3.dll" : OperatingSystem.IsLinux() ? "libe_sqlite3.so" : "libe_sqlite3.dylib";
File.Copy(Path.Combine(native, library), Path.Combine(AppContext.BaseDirectory, library), true);
if (action == "seed")
{
    var definition = new LetheWakeConfig
    {
        ProjectName = "compatibility-fixture",
        Language = "en-US",
        Sources = new() { ["source"] = new SourceConnectionConfig { InstanceId = "stub-oracle" } },
        StateDbPath = Path.Combine(work, "state.db"),
        Logging = new LoggingConfig { LogDirectory = Path.Combine(work, "logs") },
        Doris = new DorisSinkConfig { Database = "test", ClusterId = "stub-doris" },
        Tables = [new TableSyncConfig
        {
            Name = "orders", PipelineId = "frozen-pipeline", SourceName = "source", SourceTable = "ORDERS",
            TargetTable = "ods_orders", Columns = ["ID", "CREATED"], PrimaryKeys = ["ID"],
            PartitionColumn = "CREATED", IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_ORDERS", DedicatedOracleMlog = true, Initialization = InitializationMode.FromSequence,
            InitialSequence = 0, Parallelism = 1, WriteParallelism = 1
        }]
    };
    await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(definition, LetheWakeWebApp.WriteJsonOptions));
}

var config = (await HostConfiguration.ReadAsync(action == "v2" ? Path.Combine(work, "v2.json") : configPath, default)).Config;
var table = config.Tables.Single();
var plan = TablePlan.Create(config, table);
var store = new SqliteStateStore(config.StateDbPath);
await store.InitializeAsync(default);
var stub = new Probe(work, "resume");
var engine = new SyncEngineService([stub], stub, store);
if (action == "seed")
{
    var result = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
    if (!result.Succeeded || result.RowsLoaded != 1) throw new InvalidDataException(result.ErrorMessage);
    foreach (var label in new[] { "approved", "pending" })
        await store.SaveOperationAsync(plan.Identity, new PendingOperation(label, OperationKind.Script, "fixture", OperationState.Manual), default);
    await store.SaveWatermarkAsync(config.ProjectName, "unmapped", new SyncWatermark(null, 77, DateTimeOffset.UtcNow), default);
    await store.SaveColdCursorAsync(plan.Identity, new DateOnly(2025, 1, 1), default);
}
else if (action == "host")
{
    await using var app = LetheWakeWebApp.Create(
        ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None",
         "--Logging:LogLevel:Default", "None"],
        config, engine, store, ["Oracle", "Custom"], [stub], stub);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    var overview = await client.GetFromJsonAsync<JsonElement>("/api/overview");
    if (overview.GetProperty("tableCount").GetInt32() != 1) throw new InvalidDataException("overview_failed");
    var description = await client.GetFromJsonAsync<JsonElement>("/api/tables/orders/describe");
    if (!description.TryGetProperty("dorisDdl", out _)) throw new InvalidDataException("missing_legacy_ddl");
    var created = await client.PostAsJsonAsync("/api/tables", table with
        { Name = "alias", PipelineId = "alias", TargetTable = "alias_target" });
    created.EnsureSuccessStatusCode();
    (await client.DeleteAsync("/api/tables/alias")).EnsureSuccessStatusCode();
    await app.StopAsync();
}
else if (action == "advance")
{
    var position = (await store.GetCheckpointAsync(plan.Identity, default))!;
    var now = DateTimeOffset.UtcNow;
    await store.CommitAsync(plan.Identity, new RunCommit(new SyncRunReport(table.Name, SyncMode.Incremental,
        now, now, 1, 1, 1, 1, true), position with { LastSequence = 2 }, []), default);
}

var checkpoint = await store.GetCheckpointAsync(plan.Identity, default);
var pending = await store.GetPendingAsync(plan.Identity, default);
var history = await store.GetRecentSyncReportsAsync(table.Name, 20, default);
var legacy = await store.GetLegacyCheckpointAsync(config.ProjectName, "unmapped", default);
var cursor = await store.GetColdCursorAsync(plan.Identity, default);
SqliteConnection.ClearAllPools();
Console.WriteLine(JsonSerializer.Serialize(new { action, plan.SourceKey, plan.MappingHash, plan.TargetKey, plan.PipelineId,
    sequence = checkpoint?.LastSequence, legacy = legacy?.LastSequence, pending = pending.Select(p => p.Id).Order().ToArray(),
    history = history.Count, cursor }));
