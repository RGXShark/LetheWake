using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Notifications;
using LetheWake.Core.Translation;
#if LETHEWAKE_SINK_DORIS
using LetheWake.Sink.Doris;
#endif
#if LETHEWAKE_SOURCE_MYSQL
using LetheWake.Sources.MySql;
#endif
#if LETHEWAKE_SOURCE_ORACLE
using LetheWake.Sources.Oracle;
#endif
#if LETHEWAKE_STORAGE_SQLITE
using LetheWake.Storage.Sqlite;
#endif

namespace LetheWake.Host.Web;

public static class LetheWakeWebApp
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static WebApplication Create(
        string[] args,
        LetheWakeConfig config,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();

        MapApi(app, config, engine, stateStore, compiledSources);
        return app;
    }

    public static void MapApi(
        IEndpointRouteBuilder endpoints,
        LetheWakeConfig config,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources)
    {
        endpoints.MapGet("/api/i18n/{lang}", (string lang) =>
        {
            var resolved = Messages.Resolve(lang, config.Language);
            return Results.Ok(new
            {
                language = resolved == AppLanguage.ZhCn ? "zh-CN" : "en-US",
                messages = Messages.GetCatalog(resolved)
            });
        });

        endpoints.MapGet("/api/overview", async (CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var watermarks = await stateStore.GetAllWatermarksAsync(config.ProjectName, ct);
            var syncHistory = await stateStore.GetRecentSyncReportsAsync(null, 50, ct);
            var inspectHistory = await stateStore.GetRecentInspectionReportsAsync(null, 50, ct);

            return Results.Ok(new
            {
                projectName = config.ProjectName,
                defaultLanguage = Messages.Resolve(null, config.Language) == AppLanguage.ZhCn ? "zh-CN" : "en-US",
                compiledSources,
                dorisDatabase = config.Doris.Database,
                tableCount = config.Tables.Count,
                watermarkCount = watermarks.Count,
                recentLoadedRows = syncHistory.Sum(x => x.RowsLoaded),
                recentSyncFailures = syncHistory.Count(x => !x.Succeeded),
                recentMismatches = inspectHistory.Sum(x => x.Mismatches.Count),
                recentHealedPartitions = inspectHistory.Sum(x => x.HealedPartitions.Count)
            });
        });

        endpoints.MapGet("/api/tables", async (CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var watermarks = (await stateStore.GetAllWatermarksAsync(config.ProjectName, ct))
                .ToDictionary(w => w.TableName, w => w.Watermark, StringComparer.OrdinalIgnoreCase);

            var items = config.Tables.Select(t =>
            {
                watermarks.TryGetValue(t.Name, out var wm);
                config.Sources.TryGetValue(t.SourceName, out var src);
                return new
                {
                    t.Name,
                    t.SourceName,
                    SourceKind = src?.Kind.ToString() ?? "Unknown",
                    t.SourceSchema,
                    t.SourceTable,
                    t.TargetTable,
                    Strategy = t.IncrementalStrategy.ToString(),
                    t.PartitionColumn,
                    t.UpdateTimeColumn,
                    t.Parallelism,
                    t.WriteParallelism,
                    t.DownstreamMaterializedViews,
                    Watermark = wm
                };
            });

            return Results.Ok(items);
        });

        endpoints.MapGet("/api/history/sync", async (string? table, int? limit, CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var reports = await stateStore.GetRecentSyncReportsAsync(table, limit ?? 50, ct);
            return Results.Ok(reports);
        });

        endpoints.MapGet("/api/history/inspect", async (string? table, int? limit, CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var reports = await stateStore.GetRecentInspectionReportsAsync(table, limit ?? 50, ct);
            return Results.Ok(reports);
        });

        endpoints.MapGet("/api/tables/{name}/describe", async (string name, CancellationToken ct) =>
        {
            var table = FindTable(config, name);
            if (table is null)
            {
                return Results.NotFound(new { code = "table_not_found", table = name });
            }

            var schema = await engine.DescribeTableAsync(config, table, ct);
            var ddl = DorisSqlWriter.WriteCreateTableDdl(config.Doris.Database, table, schema);
            return Results.Ok(new { schema, dorisDdl = ddl });
        });

        endpoints.MapGet("/api/tables/{name}/preview", async (string name, int? limit, CancellationToken ct) =>
        {
            var table = FindTable(config, name);
            if (table is null)
            {
                return Results.NotFound(new { code = "table_not_found", table = name });
            }

            var preview = await engine.PreviewTableAsync(config, table, limit ?? 20, ct);
            return Results.Ok(preview);
        });

        endpoints.MapPost("/api/tables/{name}/sync-full", async (string name, CancellationToken ct) =>
        {
            var table = FindTable(config, name);
            if (table is null)
            {
                return Results.NotFound(new { code = "table_not_found", table = name });
            }

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Full, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/sync-inc", async (string name, CancellationToken ct) =>
        {
            var table = FindTable(config, name);
            if (table is null)
            {
                return Results.NotFound(new { code = "table_not_found", table = name });
            }

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/inspect", async (string name, bool? heal, CancellationToken ct) =>
        {
            var table = FindTable(config, name);
            if (table is null)
            {
                return Results.NotFound(new { code = "table_not_found", table = name });
            }

            var report = await engine.RunInspectionAsync(config, table, heal, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/heal-partition/{day}", async (string name, string day, CancellationToken ct) =>
        {
            var table = FindTable(config, name);
            if (table is null)
            {
                return Results.NotFound(new { code = "table_not_found", table = name });
            }

            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var partitionDay))
            {
                return Results.BadRequest(new { code = "invalid_partition_day", expected = "yyyy-MM-dd" });
            }

            var report = await engine.RebuildPartitionAsync(config, table, partitionDay, ct);
            return Results.Ok(report);
        });
    }

    public static IReadOnlyList<ISourceAdapter> BuildCompiledAdapters(out List<string> compiledNames)
    {
        var list = new List<ISourceAdapter>();
        compiledNames = [];
#if LETHEWAKE_SOURCE_ORACLE
        list.Add(new OracleSourceAdapter());
        compiledNames.Add("Oracle");
#endif
#if LETHEWAKE_SOURCE_MYSQL
        list.Add(new MySqlSourceAdapter());
        compiledNames.Add("MySql");
#endif
        return list;
    }

    private static TableSyncConfig? FindTable(LetheWakeConfig config, string name) =>
        config.Tables.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var configPath = GetOption(args, "--config") ?? "configs/lethewake.sample.json";
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"[LetheWake.Web] Config file not found: {Path.GetFullPath(configPath)}");
            return 2;
        }

        var json = await File.ReadAllTextAsync(configPath);
        var config = JsonSerializer.Deserialize<LetheWakeConfig>(json, LetheWakeWebApp.JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize LetheWake config.");

        var adapters = LetheWakeWebApp.BuildCompiledAdapters(out var compiledNames);
#if LETHEWAKE_SINK_DORIS
        using var dorisSink = new DorisStreamLoadSink();
#else
        throw new InvalidOperationException("No sink adapter compiled.");
#endif
#if LETHEWAKE_STORAGE_SQLITE
        var stateStore = new SqliteStateStore(config.StateDbPath);
#else
        throw new InvalidOperationException("No state store compiled.");
#endif
        using var notifier = new WebhookAlertNotifier();
        var fileLogger = new RollingFileLogger(config.Logging, baseFileName: "lethewake-web");
        var engine = new SyncEngineService(adapters, dorisSink, stateStore, notifier, fileLogger);

        var app = LetheWakeWebApp.Create(args, config, engine, stateStore, compiledNames);
        await app.RunAsync();
        return 0;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
