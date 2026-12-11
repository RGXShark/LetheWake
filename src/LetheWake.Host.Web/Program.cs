using System.Diagnostics;
using System.Globalization;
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

    public static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static WebApplication Create(
        string[] args,
        LetheWakeConfig config,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter>? sourceAdapters = null,
        IDorisSink? dorisSink = null,
        IAlertNotifier? alertNotifier = null,
        string? configFilePath = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.PropertyNameCaseInsensitive = true;
            opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();

        var configStore = new ConfigDocumentStore(config, configFilePath);
        var taskManager = new WebTaskManager();
        app.Lifetime.ApplicationStopping.Register(() => taskManager.Dispose());

        MapApi(
            app,
            configStore,
            taskManager,
            engine,
            stateStore,
            compiledSources,
            sourceAdapters ?? [],
            dorisSink,
            alertNotifier);
        return app;
    }

    public static void MapApi(
        IEndpointRouteBuilder endpoints,
        ConfigDocumentStore configStore,
        WebTaskManager taskManager,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter> sourceAdapters,
        IDorisSink? dorisSink,
        IAlertNotifier? alertNotifier)
    {
        endpoints.MapGet("/api/i18n/{lang}", (string lang) =>
        {
            var cfg = configStore.Current;
            var resolved = Messages.Resolve(lang, cfg.Language);
            return Results.Ok(new
            {
                language = resolved == AppLanguage.ZhCn ? "zh-CN" : "en-US",
                messages = Messages.GetCatalog(resolved)
            });
        });

        endpoints.MapGet("/api/overview", async (CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            await stateStore.InitializeAsync(ct);
            var watermarks = await stateStore.GetAllWatermarksAsync(cfg.ProjectName, ct);
            var syncHistory = await stateStore.GetRecentSyncReportsAsync(null, 50, ct);
            var inspectHistory = await stateStore.GetRecentInspectionReportsAsync(null, 50, ct);

            var heartbeatPath = HeartbeatFileStore.ResolveHeartbeatPath(cfg);
            var wdStatePath = HeartbeatFileStore.ResolveWatchdogStatePath(cfg);
            var heartbeat = await new HeartbeatFileStore(heartbeatPath).TryReadAsync(ct);
            var wdState = await HeartbeatFileStore.ReadMonitorStateAsync(wdStatePath, ct);
            var wdEval = WatchdogEvaluator.Evaluate(heartbeat, cfg.Watchdog, wdState, DateTimeOffset.UtcNow);

            return Results.Ok(new
            {
                projectName = cfg.ProjectName,
                defaultLanguage = Messages.Resolve(null, cfg.Language) == AppLanguage.ZhCn ? "zh-CN" : "en-US",
                compiledSources,
                dorisDatabase = cfg.Doris.Database,
                dorisEndpoint = cfg.Doris.DirectToBe && !string.IsNullOrWhiteSpace(cfg.Doris.BeHttpEndpoints)
                    ? cfg.Doris.BeHttpEndpoints
                    : cfg.Doris.FeHttpEndpoints,
                tableCount = cfg.Tables.Count,
                wideTableCount = cfg.WideTables.Count,
                sourceCount = cfg.Sources.Count,
                watermarkCount = watermarks.Count,
                recentLoadedRows = syncHistory.Sum(x => x.RowsLoaded),
                recentSyncFailures = syncHistory.Count(x => !x.Succeeded),
                recentMismatches = inspectHistory.Sum(x => x.Mismatches.Count),
                recentHealedPartitions = inspectHistory.Sum(x => x.HealedPartitions.Count),
                activeTaskCount = taskManager.ListRecent(50).Count(t => t.Status == "Running"),
                daemon = new
                {
                    status = wdEval.Status.ToString(),
                    code = wdEval.Code,
                    detail = wdEval.Detail,
                    pid = heartbeat?.ProcessId,
                    machineName = heartbeat?.MachineName,
                    state = heartbeat?.State,
                    cycleCount = heartbeat?.CycleCount ?? 0,
                    consecutiveFailures = heartbeat?.ConsecutiveFailures ?? 0,
                    lastBeatUtc = heartbeat?.LastBeatUtc,
                    lastError = heartbeat?.LastError,
                    watchdogAlertCount = wdState.AlertCount,
                    watchdogActiveIncident = wdState.ActiveIncident,
                    watchdogFirstDetectedUtc = wdState.FirstDetectedUtc
                }
            });
        });

        endpoints.MapGet("/api/config/sanitized", () => Results.Ok(configStore.BuildSanitizedSnapshot()));

        endpoints.MapPost("/api/check", async (CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var adapterMap = sourceAdapters.ToDictionary(a => a.Kind);
            var results = new List<object>();

            foreach (var (name, src) in cfg.Sources)
            {
                var sw = Stopwatch.StartNew();
                if (!adapterMap.TryGetValue(src.Kind, out var adapter))
                {
                    results.Add(new { name, kind = src.Kind.ToString(), role = "Source", ok = false, elapsedMs = 0L, message = "Adapter not compiled into this target build." });
                    continue;
                }

                try
                {
                    await adapter.TestConnectionAsync(src, ct);
                    results.Add(new { name, kind = src.Kind.ToString(), role = "Source", ok = true, elapsedMs = sw.ElapsedMilliseconds, message = "Connected" });
                }
                catch (Exception ex)
                {
                    results.Add(new { name, kind = src.Kind.ToString(), role = "Source", ok = false, elapsedMs = sw.ElapsedMilliseconds, message = ex.Message });
                }
            }

            if (dorisSink is not null)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    await dorisSink.TestConnectionAsync(cfg.Doris, ct);
                    results.Add(new { name = $"Doris ({cfg.Doris.Database})", kind = "Doris", role = "Sink", ok = true, elapsedMs = sw.ElapsedMilliseconds, message = $"{cfg.Doris.QueryHost}:{cfg.Doris.QueryPort}" });
                }
                catch (Exception ex)
                {
                    results.Add(new { name = $"Doris ({cfg.Doris.Database})", kind = "Doris", role = "Sink", ok = false, elapsedMs = sw.ElapsedMilliseconds, message = ex.Message });
                }
            }

            return Results.Ok(new { checkedAtUtc = DateTimeOffset.UtcNow, items = results });
        });

        endpoints.MapGet("/api/tables", async (CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            await stateStore.InitializeAsync(ct);
            var watermarks = (await stateStore.GetAllWatermarksAsync(cfg.ProjectName, ct))
                .ToDictionary(w => w.TableName, w => w.Watermark, StringComparer.OrdinalIgnoreCase);
            var syncHistory = await stateStore.GetRecentSyncReportsAsync(null, 100, ct);
            var latestByTable = syncHistory
                .GroupBy(r => r.TableName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var items = cfg.Tables.Select(t =>
            {
                watermarks.TryGetValue(t.Name, out var wm);
                latestByTable.TryGetValue(t.Name, out var latest);
                cfg.Sources.TryGetValue(t.SourceName, out var src);
                return new
                {
                    t.Name,
                    t.SourceName,
                    SourceKind = src?.Kind.ToString() ?? "Unknown",
                    t.SourceSchema,
                    t.SourceTable,
                    t.TargetTable,
                    t.Columns,
                    t.PrimaryKeys,
                    t.ExpectedSchemaFingerprint,
                    t.PartitionColumn,
                    t.UpdateTimeColumn,
                    Strategy = t.IncrementalStrategy.ToString(),
                    t.OracleMlogTable,
                    t.PurgeOracleMlogAfterSync,
                    t.MlogMaxBatchRows,
                    t.ChecksumNumericColumn,
                    t.ChecksumColumns,
                    t.Parallelism,
                    t.WriteParallelism,
                    t.BatchRowCount,
                    t.MaxBatchBytes,
                    t.LookbackSeconds,
                    t.DownstreamMaterializedViews,
                    Watermark = wm,
                    LatestSync = latest
                };
            });

            return Results.Ok(items);
        });

        endpoints.MapPost("/api/tables", async (TableSyncConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertTableAsync(body, originalName: null, ct);
                return Results.Ok(saved);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapPut("/api/tables/{name}", async (string name, TableSyncConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertTableAsync(body, originalName: name, ct);
                return Results.Ok(saved);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapDelete("/api/tables/{name}", async (string name, CancellationToken ct) =>
        {
            var deleted = await configStore.DeleteTableAsync(name, ct);
            return deleted ? Results.Ok(new { deleted = true, name }) : Results.NotFound(new { error = $"Table '{name}' not found." });
        });

        endpoints.MapGet("/api/history/sync", async (string? table, bool? onlyFailed, int? limit, CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var rows = await stateStore.GetRecentSyncReportsAsync(table, Math.Clamp(limit ?? 50, 1, 200), ct);
            if (onlyFailed == true)
            {
                rows = rows.Where(r => !r.Succeeded).ToList();
            }

            return Results.Ok(rows);
        });

        endpoints.MapGet("/api/history/inspect", async (string? table, bool? onlyMismatch, int? limit, CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var rows = await stateStore.GetRecentInspectionReportsAsync(table, Math.Clamp(limit ?? 50, 1, 200), ct);
            if (onlyMismatch == true)
            {
                rows = rows.Where(r => !r.Succeeded || r.Mismatches.Count > 0).ToList();
            }

            return Results.Ok(rows);
        });

        endpoints.MapGet("/api/tables/{name}/describe", async (string name, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            try
            {
                var schema = await engine.DescribeTableAsync(cfg, table, ct);
                var ddl = DorisSqlWriter.WriteCreateTableDdl(cfg.Doris.Database, table, schema);
                return Results.Ok(new { schema, dorisDdl = ddl });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapGet("/api/tables/{name}/preview", async (string name, int? limit, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            try
            {
                var report = await engine.PreviewTableAsync(cfg, table, Math.Clamp(limit ?? 20, 1, 100), ct);
                return Results.Ok(report);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Direct synchronous endpoints (great for CLI/API scripts & deterministic E2E tests)
        endpoints.MapPost("/api/tables/{name}/sync-full", async (string name, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            var report = await engine.RunTableSyncAsync(cfg, table, SyncMode.Full, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/sync-inc", async (string name, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            var report = await engine.RunTableSyncAsync(cfg, table, SyncMode.Incremental, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/inspect", async (string name, bool? heal, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            var report = await engine.RunInspectionAsync(cfg, table, heal, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/heal-partition/{day}", async (string name, string day, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var partitionDay))
            {
                return Results.BadRequest(new { error = "Invalid partition day format. Expected YYYY-MM-DD." });
            }

            var report = await engine.RebuildPartitionAsync(cfg, table, partitionDay, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/tables/{name}/refresh-mv", async (string name, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            if (table.DownstreamMaterializedViews.Count == 0)
            {
                return Results.BadRequest(new { error = "No downstream materialized views configured for this table." });
            }

            try
            {
                await engine.RefreshMaterializedViewsAsync(cfg, table.DownstreamMaterializedViews, ct);
                return Results.Ok(new { succeeded = true, views = table.DownstreamMaterializedViews });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Cancellable background tasks for UI operations (single table or all tables)
        endpoints.MapGet("/api/tasks", () => Results.Ok(taskManager.ListRecent(30)));

        endpoints.MapPost("/api/tasks/{taskId}/cancel", (string taskId) =>
        {
            return taskManager.TryCancel(taskId)
                ? Results.Ok(new { cancelled = true, taskId })
                : Results.NotFound(new { error = $"Running task '{taskId}' not found." });
        });

        endpoints.MapPost("/api/tasks/run", (RunTaskRequest req) =>
        {
            var cfg = configStore.Current;
            var action = (req.Action ?? string.Empty).ToLowerInvariant();

            if (action is "wide-run" or "wide-deploy" or "wide-recreate")
            {
                var wt = string.IsNullOrWhiteSpace(req.TableName) ? null : FindWideTable(cfg, req.TableName);
                if (wt is null)
                {
                    return Results.BadRequest(new { error = $"Wide table '{req.TableName}' not found." });
                }

                var task = taskManager.Start(action, wt.Name, async ct =>
                {
                    var report = action == "wide-run"
                        ? await engine.ExecuteWideTableAsync(cfg, wt, ct)
                        : await engine.DeployWideTableAsync(cfg, wt, recreate: action == "wide-recreate", ct);

                    if (!report.Succeeded)
                    {
                        throw new InvalidOperationException(report.ErrorMessage ?? "Wide table operation failed.");
                    }

                    return report.Message ?? "OK";
                });
                return Results.Accepted("/api/tasks", task);
            }

            var targetTables = string.IsNullOrWhiteSpace(req.TableName)
                ? cfg.Tables.ToList()
                : cfg.Tables.Where(t => t.Name.Equals(req.TableName, StringComparison.OrdinalIgnoreCase)).ToList();

            if (targetTables.Count == 0)
            {
                return Results.BadRequest(new { error = $"No matching table found for '{req.TableName ?? "*"}'." });
            }

            var targetLabel = string.IsNullOrWhiteSpace(req.TableName) ? $"ALL ({targetTables.Count})" : targetTables[0].Name;

            switch (action)
            {
                case "sync-inc":
                case "sync-full":
                {
                    var mode = action == "sync-full" ? SyncMode.Full : SyncMode.Incremental;
                    var task = taskManager.Start(action, targetLabel, async ct =>
                    {
                        long totalLoaded = 0;
                        var failed = new List<string>();
                        foreach (var table in targetTables)
                        {
                            ct.ThrowIfCancellationRequested();
                            var report = await engine.RunTableSyncAsync(cfg, table, mode, ct);
                            totalLoaded += report.RowsLoaded;
                            if (!report.Succeeded)
                            {
                                failed.Add($"{table.Name}: {report.ErrorMessage}");
                            }
                        }

                        if (failed.Count > 0)
                        {
                            throw new InvalidOperationException(string.Join(" | ", failed));
                        }

                        return $"Loaded {totalLoaded:N0} rows across {targetTables.Count} table(s).";
                    });
                    return Results.Accepted($"/api/tasks", task);
                }

                case "inspect-readonly":
                case "inspect-heal":
                {
                    var autoHeal = action == "inspect-heal";
                    var task = taskManager.Start(action, targetLabel, async ct =>
                    {
                        var totalDiffs = 0;
                        var totalHealed = 0;
                        var failed = new List<string>();
                        foreach (var table in targetTables)
                        {
                            ct.ThrowIfCancellationRequested();
                            var report = await engine.RunInspectionAsync(cfg, table, autoHeal, ct);
                            totalDiffs += report.Mismatches.Count;
                            totalHealed += report.HealedPartitions.Count;
                            if (!report.Succeeded)
                            {
                                failed.Add($"{table.Name}: {report.ErrorMessage}");
                            }
                        }

                        if (failed.Count > 0)
                        {
                            throw new InvalidOperationException(string.Join(" | ", failed));
                        }

                        return $"Inspected {targetTables.Count} table(s): mismatches={totalDiffs}, healed={totalHealed}.";
                    });
                    return Results.Accepted($"/api/tasks", task);
                }

                case "heal-partition":
                {
                    if (!DateOnly.TryParseExact(req.PartitionDay ?? string.Empty, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    {
                        return Results.BadRequest(new { error = "Invalid partitionDay. Expected YYYY-MM-DD." });
                    }

                    var table = targetTables[0];
                    var task = taskManager.Start("heal-partition", $"{table.Name} [{day:yyyy-MM-dd}]", async ct =>
                    {
                        var report = await engine.RebuildPartitionAsync(cfg, table, day, ct);
                        if (!report.Succeeded)
                        {
                            throw new InvalidOperationException(report.ErrorMessage ?? "Rebuild failed.");
                        }

                        return $"Rebuilt {table.Name} partition {day:yyyy-MM-dd}: {report.RowsLoaded:N0} rows.";
                    });
                    return Results.Accepted($"/api/tasks", task);
                }

                case "refresh-mv":
                {
                    var table = targetTables[0];
                    if (table.DownstreamMaterializedViews.Count == 0)
                    {
                        return Results.BadRequest(new { error = $"Table '{table.Name}' has no DownstreamMaterializedViews." });
                    }

                    var task = taskManager.Start("refresh-mv", table.Name, async ct =>
                    {
                        await engine.RefreshMaterializedViewsAsync(cfg, table.DownstreamMaterializedViews, ct);
                        return $"Refreshed {table.DownstreamMaterializedViews.Count} MV(s): {string.Join(", ", table.DownstreamMaterializedViews)}.";
                    });
                    return Results.Accepted($"/api/tasks", task);
                }

                default:
                    return Results.BadRequest(new { error = $"Unsupported task action '{req.Action}'." });
            }
        });

        endpoints.MapGet("/api/logs", (string? source, string? level, string? search, int? lines) =>
        {
            var cfg = configStore.Current;
            var baseFile = (source ?? "main").ToLowerInvariant() switch
            {
                "watchdog" => "lethewake-watchdog",
                "web" => "lethewake-web",
                _ => "lethewake"
            };

            var raw = RollingFileLogger.ReadTailLines(cfg.Logging.LogDirectory, Math.Clamp(lines ?? 200, 10, 1000), baseFile);
            var parsed = string.IsNullOrWhiteSpace(raw)
                ? []
                : raw.Replace("\r\n", "\n").Split('\n').ToList();

            if (string.Equals(level, "error", StringComparison.OrdinalIgnoreCase))
            {
                parsed = parsed.Where(l => l.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) || l.Contains("Exception", StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                parsed = parsed.Where(l => l.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            return Results.Ok(new
            {
                source = baseFile,
                logDirectory = cfg.Logging.LogDirectory,
                totalLines = parsed.Count,
                lines = parsed
            });
        });

        endpoints.MapPost("/api/watchdog/check", async (CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var heartbeatPath = HeartbeatFileStore.ResolveHeartbeatPath(cfg);
            var statePath = HeartbeatFileStore.ResolveWatchdogStatePath(cfg);
            var heartbeat = await new HeartbeatFileStore(heartbeatPath).TryReadAsync(ct);
            var prevState = await HeartbeatFileStore.ReadMonitorStateAsync(statePath, ct);
            var eval = WatchdogEvaluator.Evaluate(heartbeat, cfg.Watchdog, prevState, DateTimeOffset.UtcNow);
            return Results.Ok(new
            {
                heartbeatPath,
                status = eval.Status.ToString(),
                eval.Code,
                eval.Detail,
                eval.ShouldSendAlert,
                eval.ShouldPingDeadMansSwitch,
                heartbeat,
                monitorState = prevState
            });
        });

        endpoints.MapPost("/api/alerts/test", async (CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            if (cfg.Alerts.Channel == AlertChannelKind.None)
            {
                return Results.BadRequest(new { error = "Alert channel is set to None. Configure Alerts.Channel and WebhookUrlEnv first." });
            }

            if (alertNotifier is null)
            {
                return Results.BadRequest(new { error = "Alert notifier is not available." });
            }

            try
            {
                var notification = new AlertNotification(
                    Severity: "INFO",
                    Code: "alert_test",
                    Title: $"LetheWake Test Alert [{cfg.ProjectName}]",
                    Body: $"Test notification triggered from LetheWake Web Console on {Environment.MachineName}.",
                    OccurredAtUtc: DateTimeOffset.UtcNow);
                await alertNotifier.SendAsync(cfg.Alerts, notification, ct);
                return Results.Ok(new { sent = true, channel = cfg.Alerts.Channel.ToString() });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ==================== DORIS WIDE-TABLE STEWARD ENDPOINTS ====================
        endpoints.MapGet("/api/wide-tables", async (bool? includeDorisStatus, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            await stateStore.InitializeAsync(ct);
            var runs = await stateStore.GetRecentWideTableReportsAsync(null, 100, ct);
            var latestByName = runs
                .GroupBy(r => r.WideTableName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            Dictionary<string, DorisMaterializedViewStatus> liveMap = new(StringComparer.OrdinalIgnoreCase);
            if (includeDorisStatus == true)
            {
                try
                {
                    var live = await engine.ListDorisMaterializedViewsAsync(cfg, ct);
                    foreach (var mv in live)
                    {
                        liveMap[mv.Name] = mv;
                    }
                }
                catch
                {
                    // Doris might be unreachable during offline preview; return configured metadata gracefully.
                }
            }

            var items = cfg.WideTables.Select(w =>
            {
                latestByName.TryGetValue(w.Name, out var latest);
                liveMap.TryGetValue(w.Name, out var dorisStatus);
                return new
                {
                    w.Name,
                    Kind = w.Kind.ToString(),
                    w.Description,
                    w.UpstreamTables,
                    w.PartitionColumn,
                    w.DistributedByColumn,
                    w.GracePeriodSeconds,
                    w.QuerySql,
                    LatestRun = latest,
                    DorisStatus = dorisStatus
                };
            }).ToList();

            return Results.Ok(items);
        });

        endpoints.MapPost("/api/wide-tables", async (WideTableConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertWideTableAsync(body, originalName: null, ct);
                return Results.Ok(saved);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapPut("/api/wide-tables/{name}", async (string name, WideTableConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertWideTableAsync(body, originalName: name, ct);
                return Results.Ok(saved);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapDelete("/api/wide-tables/{name}", async (string name, CancellationToken ct) =>
        {
            var deleted = await configStore.DeleteWideTableAsync(name, ct);
            return deleted ? Results.Ok(new { deleted = true, name }) : Results.NotFound(new { error = $"Wide table '{name}' not found." });
        });

        endpoints.MapGet("/api/wide-tables/{name}/ddl", (string name) =>
        {
            var cfg = configStore.Current;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            try
            {
                var ddl = wt.Kind == WideTableKind.AsyncMv
                    ? DorisSqlWriter.WriteCreateAsyncMaterializedViewDdl(cfg.Doris.Database, wt)
                    : wt.QuerySql;
                return Results.Ok(new { name = wt.Name, kind = wt.Kind.ToString(), ddl });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapGet("/api/wide-tables/{name}/preview", async (string name, int? limit, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            try
            {
                var result = await engine.PreviewWideTableAsync(cfg, wt, Math.Clamp(limit ?? 20, 1, 100), ct);
                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapPost("/api/wide-tables/{name}/deploy", async (string name, bool? recreate, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            var report = await engine.DeployWideTableAsync(cfg, wt, recreate == true, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/wide-tables/{name}/run", async (string name, CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            var report = await engine.ExecuteWideTableAsync(cfg, wt, ct);
            return Results.Ok(report);
        });

        endpoints.MapGet("/api/wide-tables/doris-status", async (CancellationToken ct) =>
        {
            var cfg = configStore.Current;
            try
            {
                var items = await engine.ListDorisMaterializedViewsAsync(cfg, ct);
                return Results.Ok(new { database = cfg.Doris.Database, items });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        endpoints.MapGet("/api/history/wide-tables", async (string? name, int? limit, CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var rows = await stateStore.GetRecentWideTableReportsAsync(name, Math.Clamp(limit ?? 50, 1, 200), ct);
            return Results.Ok(rows);
        });
    }

    public static IReadOnlyList<ISourceAdapter> BuildCompiledAdapters(out IReadOnlyList<string> names)
    {
        var adapters = new List<ISourceAdapter>();
        var list = new List<string>();
#if LETHEWAKE_SOURCE_ORACLE
        adapters.Add(new OracleSourceAdapter());
        list.Add("Oracle");
#endif
#if LETHEWAKE_SOURCE_MYSQL
        adapters.Add(new MySqlSourceAdapter());
        list.Add("MySql");
#endif
        names = list;
        return adapters;
    }

    private static TableSyncConfig? FindTable(LetheWakeConfig config, string name) =>
        config.Tables.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static WideTableConfig? FindWideTable(LetheWakeConfig config, string name) =>
        config.WideTables.FirstOrDefault(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public sealed record RunTaskRequest(string Action, string? TableName = null, string? PartitionDay = null);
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

        var app = LetheWakeWebApp.Create(
            args,
            config,
            engine,
            stateStore,
            compiledNames,
            adapters,
            dorisSink,
            notifier,
            configPath);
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
