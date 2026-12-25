using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Notifications;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;
using LetheWake.Core.Transforms;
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

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("LetheWake.Tests")]

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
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
        string? configFilePath = null,
        IDiagnosticLog? log = null)
        => Create(ConnectorRegistry.Create(sourceAdapters ?? [], dorisSink, null), args, config, engine,
            stateStore, compiledSources, sourceAdapters, dorisSink, timeProvider: null,
            creationTokenLifetime: null, alertNotifier: alertNotifier, configFilePath: configFilePath, log: log);

    public static WebApplication Create(
        string[] args,
        LetheWakeConfig config,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter>? sourceAdapters,
        IDorisSink? dorisSink,
        TimeProvider? timeProvider,
        TimeSpan? creationTokenLifetime = null,
        IAlertNotifier? alertNotifier = null,
        string? configFilePath = null,
        IDiagnosticLog? log = null)
        => Create(ConnectorRegistry.Create(sourceAdapters ?? [], dorisSink, null), args, config, engine,
            stateStore, compiledSources, sourceAdapters, dorisSink, timeProvider, creationTokenLifetime,
            alertNotifier, configFilePath, log);

    public static WebApplication Create(
        IConnectorRegistry registry,
        string[] args,
        LetheWakeConfig config,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter>? sourceAdapters = null,
        IDorisSink? dorisSink = null,
        IAlertNotifier? alertNotifier = null,
        string? configFilePath = null,
        IDiagnosticLog? log = null)
        => Create(registry, args, config, engine, stateStore, compiledSources, sourceAdapters, dorisSink,
            timeProvider: null, creationTokenLifetime: null, alertNotifier: alertNotifier,
            configFilePath: configFilePath, log: log);

    public static WebApplication Create(
        IConnectorRegistry registry,
        string[] args,
        LetheWakeConfig config,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter>? sourceAdapters,
        IDorisSink? dorisSink,
        TimeProvider? timeProvider,
        TimeSpan? creationTokenLifetime = null,
        IAlertNotifier? alertNotifier = null,
        string? configFilePath = null,
        IDiagnosticLog? log = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.PropertyNameCaseInsensitive = true;
            // The browser preserves 64-bit log sequences as decimal strings.
            opts.SerializerOptions.NumberHandling |= JsonNumberHandling.AllowReadingFromString;
            opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var configStore = new ConfigDocumentStore(config, configFilePath);
        var taskManager = new WebTaskManager();
        builder.Services.AddSingleton(configStore);
        builder.Services.AddSingleton(taskManager);
        var app = builder.Build();
        app.UseDefaultFiles();
        // Modules use stable URLs. Revalidate their ETags after upgrades so an old
        // dependency cannot be mixed with a newer import graph on a normal reload.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache"
        });

        app.Lifetime.ApplicationStopping.Register(() => taskManager.Dispose());

        MapApi(
            registry: registry,
            endpoints: app,
            configStore: configStore,
            taskManager: taskManager,
            engine: engine,
            stateStore: stateStore,
            compiledSources: compiledSources,
            sourceAdapters: sourceAdapters ?? [],
            dorisSink: dorisSink,
            alertNotifier: alertNotifier,
            timeProvider: timeProvider,
            creationTokenLifetime: creationTokenLifetime,
            log: log,
            enableV2Edit: !args.Contains("--disable-v2-edit", StringComparer.OrdinalIgnoreCase));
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
        IAlertNotifier? alertNotifier,
        IDiagnosticLog? log = null)
        => MapApi(
            registry: ConnectorRegistry.Create(sourceAdapters, dorisSink, null),
            endpoints: endpoints,
            configStore: configStore,
            taskManager: taskManager,
            engine: engine,
            stateStore: stateStore,
            compiledSources: compiledSources,
            sourceAdapters: sourceAdapters,
            dorisSink: dorisSink,
            alertNotifier: alertNotifier,
            timeProvider: null,
            creationTokenLifetime: null,
            log: log);

    public static void MapApi(
        IEndpointRouteBuilder endpoints,
        ConfigDocumentStore configStore,
        WebTaskManager taskManager,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter> sourceAdapters,
        IDorisSink? dorisSink,
        IAlertNotifier? alertNotifier,
        TimeProvider? timeProvider,
        TimeSpan? creationTokenLifetime = null,
        IDiagnosticLog? log = null)
        => MapApi(
            registry: ConnectorRegistry.Create(sourceAdapters, dorisSink, null),
            endpoints: endpoints,
            configStore: configStore,
            taskManager: taskManager,
            engine: engine,
            stateStore: stateStore,
            compiledSources: compiledSources,
            sourceAdapters: sourceAdapters,
            dorisSink: dorisSink,
            alertNotifier: alertNotifier,
            timeProvider: timeProvider,
            creationTokenLifetime: creationTokenLifetime,
            log: log);

    public static void MapApi(
        IConnectorRegistry registry,
        IEndpointRouteBuilder endpoints,
        ConfigDocumentStore configStore,
        WebTaskManager taskManager,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter> sourceAdapters,
        IDorisSink? dorisSink,
        IAlertNotifier? alertNotifier,
        IDiagnosticLog? log = null,
        bool enableV2Edit = true)
        => MapApi(
            registry: registry,
            endpoints: endpoints,
            configStore: configStore,
            taskManager: taskManager,
            engine: engine,
            stateStore: stateStore,
            compiledSources: compiledSources,
            sourceAdapters: sourceAdapters,
            dorisSink: dorisSink,
            alertNotifier: alertNotifier,
            timeProvider: null,
            creationTokenLifetime: null,
            log: log,
            enableV2Edit: enableV2Edit);

    public static void MapApi(
        IConnectorRegistry registry,
        IEndpointRouteBuilder endpoints,
        ConfigDocumentStore configStore,
        WebTaskManager taskManager,
        ISyncEngineService engine,
        IStateStore stateStore,
        IReadOnlyList<string> compiledSources,
        IReadOnlyList<ISourceAdapter> sourceAdapters,
        IDorisSink? dorisSink,
        IAlertNotifier? alertNotifier,
        TimeProvider? timeProvider,
        TimeSpan? creationTokenLifetime = null,
        IDiagnosticLog? log = null,
        bool enableV2Edit = true)
    {
        var approvalStore = new CreateTargetApprovalStore(timeProvider, creationTokenLifetime);
        // The target readiness gate must probe the same sink adapter that will issue the DDL.
        // Usually registry already wraps this dorisSink; rebuilding the builtin bindings from the
        // explicit creator also covers custom hosts that passed a separately constructed registry.
        var gateRegistry = dorisSink is null
            ? registry
            : ConnectorRegistry.Create(sourceAdapters ?? [], dorisSink, registry);
        configStore.BindState(stateStore);
        configStore.Tasks = taskManager;
        MapDatabaseEditor(endpoints, configStore, stateStore, registry, sourceAdapters, dorisSink, taskManager, enableV2Edit);
        MapPlugins(endpoints, configStore, stateStore, registry, taskManager, enableV2Edit);
        bool missingBuiltinSink = engine is SyncEngineService && dorisSink is null &&
            !registry.Entries.Any(e => e.Descriptor.Role == "sink" && e.Descriptor.Id == BuiltInIds.Doris);
        var dispatchKey = new object();
        HostConfiguration RequestSnapshot(HttpContext http) => (HostConfiguration)http.Items[dispatchKey]!;
        endpoints = endpoints.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            // A concurrent edit must not change the selected provider between protocol
            // negotiation and execution (including a background task's first await).
            var snapshot = configStore.Snapshot;
            context.HttpContext.Items[dispatchKey] = snapshot;
            // W3 mapping edit is version-aware and must reach its own handler under a V2
            // document; the legacy-edit guard only protects the old pipeline editor routes.
            var rawRoute = (request.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText?.TrimStart('/');
            var isW3MappingEdit = string.Equals(rawRoute, "api/tables/{name}/mapping", StringComparison.Ordinal);
            if (snapshot.Config.DocumentV2 is not null && IsLegacyEdit(request) && !isW3MappingEdit)
                return Conflict("config_v2_required");
            if (RequiresV2Client(snapshot.Config, request, context.Arguments.OfType<RunTaskRequest>().FirstOrDefault()))
            {
                context.HttpContext.Response.Headers.Append("Vary", "Accept, X-LetheWake-Format");
                if (!AcceptsV2(request)) return Conflict("config_v2_required");
            }
            if (missingBuiltinSink && snapshot.Config.DocumentV2 is null && IsLegacyExecution(request))
                return Conflict("plugin_missing");
            try
            {
                return await next(context);
            }
            catch (InvalidOperationException ex) when (ex.Message is "target_busy" or "external_daemon_running" or "mapping_has_unfinished_work" or "durable_state_required")
            {
                return Conflict(ex.Message);
            }
        });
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
            var snapshot = configStore.Snapshot;
            var cfg = snapshot.Config;
            await stateStore.InitializeAsync(ct);
            int watermarkCount;
            string[] unmappedLegacy = [];
            if (stateStore is IRecoveryStore recovery)
            {
                var entries = await recovery.ListCheckpointsAsync(cfg.ProjectName, ct);
                var mapped = entries.Where(e => e.PipelineId is not null)
                    .Select(e => (e.PipelineId, e.MappingHash)).ToHashSet();
                watermarkCount = cfg.Tables.Count(t => TryPlan(cfg, t) is { } plan &&
                    mapped.Contains((plan.PipelineId, plan.MappingHash)));
                unmappedLegacy = entries.Where(e => e.PipelineId is null).Select(e => e.Name).ToArray();
            }
            else
            {
                watermarkCount = (await stateStore.GetAllWatermarksAsync(cfg.ProjectName, ct)).Count;
            }
            var syncHistory = await stateStore.GetRecentSyncReportsAsync(null, 50, ct);
            var inspectHistory = await InspectionStatus.ProjectAsync(cfg, stateStore,
                await stateStore.GetRecentInspectionReportsAsync(null, 50, ct), ct);

            var heartbeatPath = HeartbeatFileStore.ResolveHeartbeatPath(cfg);
            var wdStatePath = HeartbeatFileStore.ResolveWatchdogStatePath(cfg);
            var heartbeat = await new HeartbeatFileStore(heartbeatPath, log).TryReadAsync(ct);
            var wdState = await HeartbeatFileStore.ReadMonitorStateAsync(wdStatePath, ct, log);
            var wdEval = WatchdogEvaluator.Evaluate(heartbeat, cfg.Watchdog, wdState, DateTimeOffset.UtcNow, language: Messages.Resolve(null, cfg.Language));

            return Results.Ok(new
            {
                projectName = cfg.ProjectName,
                workspace = configStore.Workspace?.Describe(),
                configVersion = snapshot.Version,
                catalogVersion = registry.CatalogVersion,
                pluginRestartRequired = registry is ICatalogStatus { RestartRequired: true },
                formatVersion = cfg.DocumentV2 is null ? 1 : 2,
                defaultLanguage = Messages.Resolve(null, cfg.Language) == AppLanguage.ZhCn ? "zh-CN" : "en-US",
                compiledSources,
                dorisDatabase = HasDoris(cfg) ? cfg.Doris.Database : null,
                dorisEndpoint = !HasDoris(cfg) ? null : cfg.Doris.DirectToBe && !string.IsNullOrWhiteSpace(cfg.Doris.BeHttpEndpoints)
                    ? cfg.Doris.BeHttpEndpoints
                    : cfg.Doris.FeHttpEndpoints,
                tableCount = cfg.Tables.Count,
                wideTableCount = cfg.WideTables.Count,
                sourceCount = cfg.DocumentV2 is null ? cfg.Sources.Count : cfg.Connections.Values.Count(c => c.Role == "source"),
                watermarkCount,
                unmappedLegacy,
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
                    credentialsReady = heartbeat?.CredentialsReady,
                    pid = heartbeat?.ProcessId,
                    machineName = heartbeat?.MachineName,
                    state = heartbeat?.State,
                    cycleCount = heartbeat?.CycleCount ?? 0,
                    consecutiveFailures = heartbeat?.ConsecutiveFailures ?? 0,
                    lastBeatUtc = heartbeat?.LastBeatUtc,
                    lastError = heartbeat?.LastError,
                    configVersion = heartbeat?.ConfigVersion,
                    catalogVersion = heartbeat?.CatalogVersion,
                    requestedConfigVersion = heartbeat?.RequestedConfigVersion,
                    configReloadError = heartbeat?.ConfigReloadError,
                    restartRequired = heartbeat?.RestartRequired ?? false,
                    activeTable = heartbeat?.ActiveTable,
                    activeStage = heartbeat?.ActiveStage,
                    lastProgressUtc = heartbeat?.LastProgressUtc,
                    progressRows = heartbeat?.ProgressRows,
                    progressByTable = heartbeat?.ProgressByTable,
                    watchdogAlertCount = wdState.AlertCount,
                    watchdogActiveIncident = wdState.ActiveIncident,
                    watchdogFirstDetectedUtc = wdState.FirstDetectedUtc
                }
            });
        });

        endpoints.MapGet("/api/config/sanitized", () => Results.Ok(configStore.BuildSanitizedSnapshot()));

        endpoints.MapPost("/api/check", async (HttpContext http, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            if (cfg.DocumentV2 is not null) return await CheckConnectionsAsync(cfg, registry, null, ct);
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
                    results.Add(new { name, kind = src.Kind.ToString(), role = "Source", ok = false, elapsedMs = sw.ElapsedMilliseconds, message = ConnectionFailure(ex) });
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
                    results.Add(new { name = $"Doris ({cfg.Doris.Database})", kind = "Doris", role = "Sink", ok = false, elapsedMs = sw.ElapsedMilliseconds, message = ConnectionFailure(ex) });
                }
            }

            return Results.Ok(new { checkedAtUtc = DateTimeOffset.UtcNow, items = results });
        });

        endpoints.MapGet("/api/tables", async (HttpContext http, CancellationToken ct) =>
        {
            var snapshot = RequestSnapshot(http);
            var cfg = snapshot.Config;
            await stateStore.InitializeAsync(ct);
            var recovery = stateStore as IRecoveryStore;
            var syncHistory = await stateStore.GetRecentSyncReportsAsync(null, 100, ct);
            var latestByTable = syncHistory
                .GroupBy(r => r.TableName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            // One project-wide read-only classification for the whole request. Every table item
            // projects from this same list; there is no per-table classification loop, remote
            // recheck or write here. A host without durable review storage keeps an empty list.
            IReadOnlyList<RecoveryReviewBatch> classifiedBatches = [];
            if (stateStore is IRecoveryReviewStore)
            {
                var recoveryReview = new RecoveryReviewService(stateStore, registry, timeProvider);
                classifiedBatches = await recoveryReview.ClassifyProjectBatchesReadOnlyAsync(
                    cfg, snapshot.Version, ct);
            }

            var pendingByTable = new Dictionary<string, IReadOnlyList<PendingOperation>>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<(TableSyncConfig Table, TablePlan? Plan, SyncWatermark? Watermark,
                IReadOnlyList<PendingOperation> Pending, IReadOnlyList<TransferBatch> Batches)>(cfg.Tables.Count);
            foreach (var t in cfg.Tables)
            {
                // A display-name lookup could show the previous target's watermark after remapping.
                var plan = TryPlan(cfg, t);
                SyncWatermark? wm = null;
                IReadOnlyList<PendingOperation> pending = [];
                IReadOnlyList<TransferBatch> batches = [];
                if (plan is not null)
                {
                    wm = recovery is null
                        ? await stateStore.GetWatermarkAsync(cfg.ProjectName, t.Name, ct)
                        : await recovery.GetCheckpointAsync(plan.Identity, ct);
                    if (recovery is not null)
                    {
                        pending = await recovery.GetPendingAsync(plan.Identity, ct);
                        batches = await recovery.GetOpenBatchesAsync(plan.Identity, ct);
                    }
                }

                pendingByTable[t.Name] = pending;
                rows.Add((t, plan, wm, pending, batches));
            }

            var summaries = RecoveryEvidenceSummaryProjector.ProjectByTable(cfg, classifiedBatches, pendingByTable);
            var items = new List<object>(cfg.Tables.Count);
            foreach (var row in rows)
            {
                var t = row.Table;
                latestByTable.TryGetValue(t.Name, out var latest);
                cfg.Sources.TryGetValue(t.SourceName, out var src);
                var draft = PipelineDocument(cfg, t);
                var actions = ActionList(cfg, t, registry);
                summaries.TryGetValue(t.Name, out var recoverySummary);
                items.Add(new
                {
                    t.Name,
                    PipelineId = row.Plan?.PipelineId ?? t.PipelineId ?? t.Name,
                    MappingHash = row.Plan?.MappingHash,
                    PlanValid = row.Plan is not null && (draft is null || actions.Any(a => a.Allowed)),
                    Actions = actions,
                    ReadOnly = draft is not null && (!enableV2Edit || !ConfigDocumentStore.Editable(cfg.DocumentV2!, draft, registry)),
                    RecoveryAvailable = recovery is not null,
                    t.TargetName,
                    TargetProviderId = PlanCompiler.TargetId(cfg, t),
                    Transforms = TransformList(draft, registry),
                    t.Initialization,
                    t.InitialTime,
                    InitialSequence = t.InitialSequence?.ToString(CultureInfo.InvariantCulture),
                    t.LegacyMappingHash,
                    t.DedicatedOracleMlog,
                    OpenBatches = row.Batches.Select(b => new
                    {
                        b.Label, b.Stage, b.ExpectedRows, LoadedRows = b.Receipt?.LoadedRows, State = b.Receipt?.State
                    }).ToArray(),
                    Pending = row.Pending.Select(p => new
                    {
                        p.Kind,
                        p.State,
                        p.Id,
                        Script = p.Kind == OperationKind.Script && p.State == OperationState.Manual ? p.Name : null
                    }).ToArray(),
                    // The single evidence-classified source for every browser summary. The
                    // legacy OpenBatches/Pending fields above stay for old clients.
                    RecoverySummary = recoverySummary,
                    t.SourceName,
                    SourceKind = draft is null ? src?.Kind.ToString() ?? "Unknown" : PlanCompiler.SourceId(cfg, t),
                    t.SourceSchema,
                    t.SourceTable,
                    t.TargetTable,
                    t.Columns,
                    t.PrimaryKeys,
                    t.ExpectedSchemaFingerprint,
                    t.PartitionColumn,
                    t.UpdateTimeColumn,
                    Strategy = t.StrategyId ?? t.IncrementalStrategy.ToString(),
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
                    Watermark = row.Watermark,
                    LastSequenceText = row.Watermark?.LastSequence?.ToString(CultureInfo.InvariantCulture),
                    LatestSync = latest
                });
            }

            return Results.Ok(items);
        });

        endpoints.MapPost("/api/tables/{name}/pending/{id}/confirm-script",
            async (HttpContext http, string name, string id, ConfirmScriptRequest body, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var lang = Messages.Resolve(null, cfg.Language);
            var table = FindTable(cfg, name);
            if (table is null) return Results.NotFound(new { error = Messages.Get(lang, "web.ui.notFound") });
            if (!body.ConfirmedApplied || string.IsNullOrWhiteSpace(body.MappingHash))
            {
                return Results.BadRequest(new { error = Messages.Get(lang, "web.host.confirmRequired") });
            }

            try
            {
                await ManualScriptReview.ConfirmAppliedAsync(stateStore, cfg, table, id,
                    body.MappingHash, body.ConfirmedApplied, ct);
                return Results.Ok(new { confirmed = true, id });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = Messages.Format(lang, "host.reviewRejected", SafeErrorMessage(cfg, ex)) });
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new { error = Messages.Get(lang, "web.host.invalid") });
            }
        });

        endpoints.MapPost("/api/tables", async (TableSyncConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertTableAsync(body, originalName: null, ct);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex) when (ex.Message is "target_busy" or "external_daemon_running")
            {
                return Conflict(ex.Message);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(configStore.Current, ex) });
            }
        });

        endpoints.MapPut("/api/tables/{name}", async (string name, TableSyncConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertTableAsync(body, originalName: name, ct);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex) when (ex.Message is "target_busy" or "external_daemon_running")
            {
                return Conflict(ex.Message);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(configStore.Current, ex) });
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
            var rows = await InspectionStatus.ProjectAsync(configStore.Current, stateStore,
                await stateStore.GetRecentInspectionReportsAsync(table, Math.Clamp(limit ?? 50, 1, 200), ct), ct);
            if (onlyMismatch == true)
            {
                rows = rows.Where(r => !r.Succeeded || r.Mismatches.Count > 0).ToList();
            }

            return Results.Ok(rows);
        });

        endpoints.MapPost("/api/tables/{name}/create-target", async (HttpContext http, string name,
            CreateDestinationRequest request, CancellationToken ct) =>
        {
            if (!IsLocalEditor(http) || !enableV2Edit || !configStore.IsWritable ||
                dorisSink is not IDestinationTableCreator creator) return Results.StatusCode(403);
            var snapshot = RequestSnapshot(http);
            var cfg = snapshot.Config;
            var table = FindTable(cfg, name);
            if (table is null || PlanCompiler.TargetId(cfg, table) != BuiltInIds.Doris)
                return Conflict("plugin_capability_unsupported");
            if (Denied(cfg, table, registry, "ddl") is { } blocked) return blocked;
            if (!request.Confirmed) return Conflict("confirmation_required");
            try
            {
                // Freeze the trusted identity/target before the lock so every later check (DDL,
                // approval context, target probe and recovery inventory) reads one snapshot only.
                var context = ExecutionBindingFactory.CreateContext(cfg, table);
                var frozenConfig = context.GetFrozenConfig();
                var frozenTable = context.GetFrozenTable();
                var trusted = context.Binding;
                var plan = trusted.Plan;
                await stateStore.InitializeAsync(ct);
                await using var guard = await stateStore.TryAcquireTableLockAsync("target", plan.TargetKey, ct);
                if (guard is null) return Conflict("target_busy");
                var schema = await engine.DescribeTableAsync(frozenConfig, frozenTable, ct);
                using var transforms = CompileCreateTargetTransforms(frozenConfig, frozenTable, schema, registry);
                var output = transforms?.OutputTable ?? frozenTable;
                var outputSchema = transforms?.OutputSchema ?? schema;
                var ddl = frozenConfig.DocumentV2 is null
                    ? DorisSqlWriter.WriteCreateTableDdl(frozenConfig.Doris.Database, frozenTable, schema)
                    : DorisSqlWriter.WriteCreateTableDdl(frozenConfig.Doris.Database, output, outputSchema);
                var approvalContext = CreateTargetApproval.Context(frozenConfig.ProjectName, frozenTable, plan,
                    snapshot.Version, ddl);
                var rejection = configStore.Snapshot.Version != snapshot.Version
                    ? CreateTargetApprovalCodes.ConfigChanged
                    : approvalStore.Validate(request.Token, approvalContext);
                if (rejection is not null)
                {
                    return Results.Json(CreateTargetApprovalFailurePayload(frozenConfig, frozenTable, plan,
                            snapshot.Version, rejection),
                        statusCode: StatusCodes.Status409Conflict);
                }

                // The recovery journal is mandatory for this operation: a state store without the
                // append-only ledger cannot prove that no unfinished work exists on the target.
                if (stateStore is not IRecoveryStore journal)
                {
                    return Conflict("durable_state_required");
                }

                // One creation-specific gate inside the already held target lock. It composes the
                // read-only recovery inventory (same mapping, cross-mapping same target and only
                // other targets filtered), the optional target readiness probe and the unified
                // preflight evaluator. No SQLite write transaction is open and no second target
                // lock is acquired here.
                var provider = gateRegistry.Resolve("sink", PlanCompiler.TargetId(frozenConfig, frozenTable));
                var binding = CreateTargetPlanBinding(frozenConfig, frozenTable, registry,
                    transforms?.OutputSchema.Fingerprint);
                var preflight = await SyncExecutionGate.EvaluateBeforeOperationAsync(new SyncExecutionGateRequest
                {
                    Config = frozenConfig,
                    Input = frozenTable,
                    Output = output,
                    SourceSchema = schema,
                    OutputSchema = outputSchema,
                    TrustedBinding = trusted,
                    PlanBinding = binding,
                    Provider = provider,
                    Journal = journal,
                    Operation = PreflightOperation.CreateTarget,
                    ConfigVersion = snapshot.Version,
                    SkipSourceStrategy = true
                }, ct);
                if (preflight.IsBlocked ||
                    !preflight.AllowedActions.Contains("create_target", StringComparer.Ordinal))
                {
                    return Results.Json(CreateTargetFailurePayload(frozenConfig, frozenTable, plan,
                        snapshot.Version, preflight), statusCode: StatusCodes.Status409Conflict);
                }

                // The probe/gate is read-only and may take time. Recheck the configuration snapshot
                // and consume the approval atomically immediately before the only mutating call:
                // even a concurrent double-click, a replay or an exception from the DDL call can
                // never authorize a second create with the same token.
                if (configStore.Snapshot.Version != snapshot.Version)
                {
                    return Results.Json(CreateTargetApprovalFailurePayload(frozenConfig, frozenTable, plan,
                        snapshot.Version, CreateTargetApprovalCodes.ConfigChanged),
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (!approvalStore.TryConsume(request.Token))
                {
                    var code = approvalStore.Validate(request.Token, approvalContext) ??
                               CreateTargetApprovalCodes.Replayed;
                    return Results.Json(CreateTargetApprovalFailurePayload(frozenConfig, frozenTable, plan,
                        snapshot.Version, code), statusCode: StatusCodes.Status409Conflict);
                }

                await creator.CreateMissingTableAsync(frozenConfig.Doris, new SqlStatement(ddl, []), ct);
                // A successful DDL call is not proof of readiness. Probe again immediately and
                // expose the created/ready distinction instead of blindly reporting a ready target.
                var (postFacts, postSupportsProbe) =
                    await ProbeTargetReadinessAsync(dorisSink, frozenConfig.Doris, output, outputSchema, ct);
                return Results.Json(CreateTargetCreatedPayload(frozenConfig, output, plan, snapshot.Version, postFacts,
                    postSupportsProbe), statusCode: StatusCodes.Status200OK);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return Conflict(ConnectionFailure(error));
            }
        });

        endpoints.MapGet("/api/tables/{name}/describe", async (HttpContext http, string name, CancellationToken ct) =>
        {
            var snapshot = RequestSnapshot(http);
            var cfg = snapshot.Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            try
            {
                if (Denied(cfg, table, registry, "describe") is { } blocked) return blocked;
                var schema = await engine.DescribeTableAsync(cfg, table, ct);
                if (cfg.DocumentV2 is null)
                {
                    var definition = DorisSqlWriter.WriteCreateTableDdl(cfg.Doris.Database, table, schema);
                    CreateTargetApprovalIssue? issue = null;
                    if (enableV2Edit && IsLocalEditor(http))
                    {
                        issue = approvalStore.Issue(CreateTargetApproval.Context(cfg.ProjectName, table,
                            TablePlan.Create(cfg, table), snapshot.Version, definition));
                    }
                    string? token = issue?.Token;
                    string? expiresAtUtc = issue is null
                        ? null
                        : CreateTargetApproval.FormatExpiry(issue.ExpiresAtUtc);
                    return Results.Ok(new
                    {
                        schema,
                        dorisDdl = definition,
                        creationToken = token,
                        creationTokenExpiresAtUtc = expiresAtUtc
                    });
                }
                var ddl = Denied(cfg, table, registry, "ddl") is null ? PlanCompiler.Ddl(cfg, table, schema, registry) : null;
                var projected = schema with
                {
                    Columns = SchemaFingerprint.Project(schema, table),
                    Fingerprint = SchemaFingerprint.ComputeProjection(schema, table)
                };
                using var transforms = TransformChain.Compile(table, projected, registry,
                    registry.Resolve("source", PlanCompiler.SourceId(cfg, table)).Descriptor.Has("appendOnly"),
                    registry.Resolve("sink", PlanCompiler.TargetId(cfg, table)).Descriptor.Has("delete"));
                var inputColumns = projected.Columns.Select(c => c.Name);
                var outputColumns = transforms.OutputSchema.Columns.Select(c => c.Name);
                if (PlanCompiler.TargetId(cfg, table) == BuiltInIds.Doris)
                {
                    CreateTargetApprovalIssue? issue = null;
                    if (ddl != null && enableV2Edit && IsLocalEditor(http))
                    {
                        issue = approvalStore.Issue(CreateTargetApproval.Context(cfg.ProjectName, table,
                            TablePlan.Create(cfg, table), snapshot.Version, ddl));
                    }
                    string? token = issue?.Token;
                    string? expiresAtUtc = issue is null
                        ? null
                        : CreateTargetApproval.FormatExpiry(issue.ExpiresAtUtc);
                    return Results.Ok(new
                    {
                        schema,
                        ddl,
                        dorisDdl = ddl,
                        inputColumns,
                        outputColumns,
                        creationToken = token,
                        creationTokenExpiresAtUtc = expiresAtUtc
                    });
                }
                return Results.Ok(new { schema, ddl, inputColumns, outputColumns });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.BadRequest(new { error = cfg.DocumentV2 is null ? SafeErrorMessage(cfg, ex) : SafeCode(ex) });
            }
        });

        endpoints.MapGet("/api/tables/{name}/preview", async (HttpContext http, string name, int? limit, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            try
            {
                if (Denied(cfg, table, registry, "preview") is { } blocked) return blocked;
                var report = await engine.PreviewTableAsync(cfg, table, Math.Clamp(limit ?? 20, 1, 100), ct);
                return Results.Ok(report);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.BadRequest(new { error = cfg.DocumentV2 is null ? SafeErrorMessage(cfg, ex) : SafeCode(ex) });
            }
        });

        // Direct synchronous endpoints (great for CLI/API scripts & deterministic E2E tests)
        endpoints.MapPost("/api/tables/{name}/sync-full", async (HttpContext http, string name, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            if (Denied(cfg, table, registry, "sync-full") is { } blocked) return blocked;
            var report = await engine.RunTableSyncAsync(cfg, table, SyncMode.Full, ct);
            if (report.Succeeded) return Results.Ok(report);
            var failure = await DescribeFailureAsync(engine, cfg, table, report.ErrorMessage,
                PreflightOperation.SyncFull, ct);
            return Results.Json(ReportWithFailure(report, failure));
        });

        endpoints.MapPost("/api/tables/{name}/sync-inc", async (HttpContext http, string name, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            if (Denied(cfg, table, registry, "sync-inc") is { } blocked) return blocked;
            var report = await engine.RunTableSyncAsync(cfg, table, SyncMode.Incremental, ct);
            if (report.Succeeded) return Results.Ok(report);
            var failure = await DescribeFailureAsync(engine, cfg, table, report.ErrorMessage,
                PreflightOperation.SyncIncremental, ct);
            return Results.Json(ReportWithFailure(report, failure));
        });

        endpoints.MapPost("/api/tables/{name}/inspect", async (HttpContext http, string name, bool? heal, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            var action = (heal ?? cfg.Inspection.AutoHealOnMismatch) ? "inspect-heal" : "inspect-readonly";
            if (Denied(cfg, table, registry, action) is { } blocked) return blocked;
            var report = await engine.RunInspectionAsync(cfg, table, heal, ct);
            var failed = !report.Succeeded || report.ColdReport?.Succeeded == false;
            if (!failed) return Results.Ok(report);
            var failing = report.Succeeded ? report.ColdReport! : report;
            var operation = action == "inspect-heal" ? PreflightOperation.InspectAutoHeal : PreflightOperation.InspectReadOnly;
            var failure = await DescribeFailureAsync(engine, cfg, table, failing.ErrorMessage, operation, ct);
            return Results.Json(ReportWithFailure(report, failure));
        });

        async Task<IResult> RebuildPartitionAsync(HttpContext http, string name, string day, CancellationToken ct)
        {
            var cfg = RequestSnapshot(http).Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var partitionDay))
            {
                return Results.BadRequest(new { error = "Invalid partition day format. Expected YYYY-MM-DD." });
            }

            if (Denied(cfg, table, registry, "heal-partition") is { } blocked) return blocked;
            var report = await engine.RebuildPartitionAsync(cfg, table, partitionDay, ct);
            if (report.Succeeded) return Results.Ok(report);
            var failure = await DescribeFailureAsync(engine, cfg, table, report.ErrorMessage,
                PreflightOperation.RebuildPartition, ct);
            return Results.Json(ReportWithFailure(report, failure));
        }

        endpoints.MapPost("/api/tables/{name}/heal-partition/{day}", (HttpContext http, string name, string day, CancellationToken ct) =>
            RebuildPartitionAsync(http, name, day, ct));
        // Same guarded operation under the canonical rebuild name. The legacy path above stays
        // byte-for-byte compatible with existing callers and with the frozen route inventory.
        endpoints.MapPost("/api/tables/{name}/rebuild-partition/{day}", (HttpContext http, string name, string day, CancellationToken ct) =>
            RebuildPartitionAsync(http, name, day, ct));
        endpoints.MapPost("/api/tables/{name}/rebuild-partition", async (HttpContext http, string name, CancellationToken ct) =>
        {
            var day = http.Request.Query["day"].ToString();
            if (string.IsNullOrWhiteSpace(day) && http.Request.HasJsonContentType())
            {
                try
                {
                    using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (document.RootElement.TryGetProperty("day", out var value) && value.ValueKind == JsonValueKind.String)
                            day = value.GetString() ?? "";
                        else if (document.RootElement.TryGetProperty("partitionDay", out var partitionDay) &&
                                 partitionDay.ValueKind == JsonValueKind.String)
                            day = partitionDay.GetString() ?? "";
                    }
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "Invalid partition day format. Expected YYYY-MM-DD." });
                }
            }

            return await RebuildPartitionAsync(http, name, day, ct);
        });

        endpoints.MapPost("/api/tables/{name}/refresh-mv", async (HttpContext http, string name, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var table = FindTable(cfg, name);
            if (table is null)
            {
                return Results.NotFound(new { error = $"Table '{name}' not found." });
            }

            if (Denied(cfg, table, registry, "refresh-mv") is { } blocked) return blocked;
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
                return Results.BadRequest(new { error = SafeErrorMessage(cfg, ex) });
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

        endpoints.MapPost("/api/tasks/run", (HttpContext http, RunTaskRequest req) =>
        {
            var snapshot = RequestSnapshot(http);
            var cfg = snapshot.Config;
            WebTaskSnapshot Queue(string command, string target, Func<CancellationToken, Task<TaskSummary>> work) =>
                taskManager.Start(command, target, work, snapshot.Version, registry.CatalogVersion);
            var action = (req.Action ?? string.Empty).ToLowerInvariant();
            var language = Messages.Resolve(req.Language, cfg.Language);
            TaskSummary Summarize(string key, params object[] values) => new(
                Messages.Format(language, key, values), key,
                values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).ToArray());
            async Task<string> TaskFailureAsync(TableSyncConfig table, string? errorMessage,
                PreflightOperation operation, CancellationToken ct)
            {
                var detail = await DescribeFailureAsync(engine, cfg, table, errorMessage, operation, ct);
                if (detail is null)
                {
                    return $"{table.Name}: {errorMessage}";
                }

                HostFailureMessage? localized = null;
                if (detail.Messages is not null)
                {
                    detail.Messages.TryGetValue(language == AppLanguage.ZhCn ? "zh-CN" : "en-US", out localized);
                }
                var reason = localized?.Reason ?? detail.Reason ?? string.Empty;
                var next = localized?.NextStep ?? detail.NextStep ?? string.Empty;
                return $"{table.Name}: {errorMessage} [targetTable={table.TargetTable}; nextStepCode={detail.NextStepCode ?? "-"}] {reason} {next}"
                    .TrimEnd();
            }

            if (action is "wide-run" or "wide-deploy" or "wide-recreate")
            {
                var wt = string.IsNullOrWhiteSpace(req.TableName) ? null : FindWideTable(cfg, req.TableName);
                if (wt is null)
                {
                    return Results.BadRequest(new { error = $"Wide table '{req.TableName}' not found." });
                }

                if (WideDenied(cfg, wt, registry, action) is { } blocked) return blocked;
                var task = Queue(action, wt.Name, async ct =>
                {
                    var report = action == "wide-run"
                        ? await engine.ExecuteWideTableAsync(cfg, wt, ct)
                        : await engine.DeployWideTableAsync(cfg, wt, recreate: action == "wide-recreate", ct);

                    if (!report.Succeeded)
                    {
                        throw new InvalidOperationException(report.ErrorMessage ?? "Wide table operation failed.");
                    }

                    return Summarize(wt.Kind == WideTableKind.SqlScript ? "web.flow.script"
                        : action == "wide-run" ? "web.flow.submitted" : "web.flow.deployed", wt.Name);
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

            foreach (var candidate in targetTables)
            {
                if (Denied(cfg, candidate, registry, action) is { } blocked) return blocked;
            }
            var targetLabel = string.IsNullOrWhiteSpace(req.TableName) ? $"ALL ({targetTables.Count})" : targetTables[0].Name;

            switch (action)
            {
                case "sync-inc":
                case "sync-full":
                {
                    var mode = action == "sync-full" ? SyncMode.Full : SyncMode.Incremental;
                    var task = Queue(action, targetLabel, async ct =>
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
                                failed.Add(await TaskFailureAsync(table, report.ErrorMessage,
                                    mode == SyncMode.Full ? PreflightOperation.SyncFull : PreflightOperation.SyncIncremental, ct));
                            }
                        }

                        if (failed.Count > 0)
                        {
                            throw new InvalidOperationException(string.Join(" | ", failed));
                        }

                        return Summarize("web.flow.syncSummary", targetTables.Count, totalLoaded.ToString("N0", CultureInfo.InvariantCulture));
                    });
                    return Results.Accepted($"/api/tasks", task);
                }

                case "inspect-readonly":
                case "inspect-heal":
                {
                    var autoHeal = action == "inspect-heal";
                    var task = Queue(action, targetLabel, async ct =>
                    {
                        var totalDiffs = 0;
                        var totalHealed = 0;
                        var totalVerified = 0;
                        var skipped = 0;
                        var failed = new List<string>();
                        foreach (var table in targetTables)
                        {
                            ct.ThrowIfCancellationRequested();
                            var report = await engine.RunInspectionAsync(cfg, table, autoHeal, ct);
                            if (report.Skipped) skipped++;
                            totalDiffs += report.Mismatches.Count + (report.ColdReport?.Mismatches.Count ?? 0);
                            totalHealed += report.HealedPartitions.Count + (report.ColdReport?.HealedPartitions.Count ?? 0);
                            totalVerified += (report.VerifiedPartitions?.Count ?? 0) + (report.ColdReport?.VerifiedPartitions?.Count ?? 0);
                            if (!report.Succeeded || report.ColdReport?.Succeeded == false)
                            {
                                var errorMessage = report.Succeeded ? report.ColdReport?.ErrorMessage : report.ErrorMessage;
                                failed.Add(await TaskFailureAsync(table, errorMessage,
                                    autoHeal ? PreflightOperation.InspectAutoHeal : PreflightOperation.InspectReadOnly, ct));
                            }
                        }

                        if (failed.Count > 0)
                        {
                            throw new InvalidOperationException(string.Join(" | ", failed));
                        }

                        return Summarize("web.flow.checkSummary",
                            targetTables.Count - skipped, skipped, totalDiffs, totalHealed, totalVerified);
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
                    var task = Queue("heal-partition", $"{table.Name} [{day:yyyy-MM-dd}]", async ct =>
                    {
                        var report = await engine.RebuildPartitionAsync(cfg, table, day, ct);
                        if (!report.Succeeded)
                        {
                            throw new InvalidOperationException(await TaskFailureAsync(table,
                                report.ErrorMessage ?? "Rebuild failed.", PreflightOperation.RebuildPartition, ct));
                        }

                        return Summarize("web.flow.repairSummary", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), report.RowsLoaded.ToString("N0", CultureInfo.InvariantCulture));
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

                    var task = Queue("refresh-mv", table.Name, async ct =>
                    {
                        await engine.RefreshMaterializedViewsAsync(cfg, table.DownstreamMaterializedViews, ct);
                        return Summarize("web.flow.refreshSummary", table.DownstreamMaterializedViews.Count);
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
            var heartbeat = await new HeartbeatFileStore(heartbeatPath, log).TryReadAsync(ct);
            var prevState = await HeartbeatFileStore.ReadMonitorStateAsync(statePath, ct, log);
            var eval = WatchdogEvaluator.Evaluate(heartbeat, cfg.Watchdog, prevState, DateTimeOffset.UtcNow, language: Messages.Resolve(null, cfg.Language));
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
                return Results.BadRequest(new { error = SafeErrorMessage(cfg, ex) });
            }
        });

        // ==================== DORIS WIDE-TABLE STEWARD ENDPOINTS ====================
        endpoints.MapGet("/api/wide-tables", async (HttpContext http, bool? includeDorisStatus, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            await stateStore.InitializeAsync(ct);
            var runs = await stateStore.GetRecentWideTableReportsAsync(null, 100, ct);
            var latestByName = runs
                .GroupBy(r => r.WideTableName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            Dictionary<string, DorisMaterializedViewStatus> liveMap = new(StringComparer.OrdinalIgnoreCase);
            if (includeDorisStatus == true && HasDoris(cfg))
            {
                try
                {
                    var live = await engine.ListDorisMaterializedViewsAsync(cfg, ct);
                    foreach (var mv in live)
                    {
                        liveMap[mv.Name] = mv;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log?.Error("doris_view_status_unavailable", ex);
                }
            }

            var items = cfg.WideTables.Select(w =>
            {
                latestByName.TryGetValue(w.Name, out var latest);
                liveMap.TryGetValue(w.Name, out var dorisStatus);
                return new
                {
                    w.Name,
                    Target = cfg.Connections.Values.FirstOrDefault(c => c.ProviderId == BuiltInIds.Doris)?.Name,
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
            catch (InvalidOperationException ex) when (ex.Message is "target_busy" or "external_daemon_running")
            {
                return Conflict(ex.Message);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(configStore.Current, ex) });
            }
        });

        endpoints.MapPut("/api/wide-tables/{name}", async (string name, WideTableConfig body, CancellationToken ct) =>
        {
            try
            {
                var saved = await configStore.UpsertWideTableAsync(body, originalName: name, ct);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex) when (ex.Message is "target_busy" or "external_daemon_running")
            {
                return Conflict(ex.Message);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(configStore.Current, ex) });
            }
        });

        endpoints.MapDelete("/api/wide-tables/{name}", async (string name, CancellationToken ct) =>
        {
            var deleted = await configStore.DeleteWideTableAsync(name, ct);
            return deleted ? Results.Ok(new { deleted = true, name }) : Results.NotFound(new { error = $"Wide table '{name}' not found." });
        });

        endpoints.MapGet("/api/wide-tables/{name}/ddl", (HttpContext http, string name) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            try
            {
                if (WideDenied(cfg, wt, registry, "wide-deploy") is { } blocked) return blocked;
                var ddl = wt.Kind == WideTableKind.AsyncMv
                    ? DorisSqlWriter.WriteCreateAsyncMaterializedViewDdl(cfg.Doris.Database, wt)
                    : wt.QuerySql;
                return Results.Ok(new { name = wt.Name, kind = wt.Kind.ToString(), ddl });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(cfg, ex) });
            }
        });

        endpoints.MapGet("/api/wide-tables/{name}/preview", async (HttpContext http, string name, int? limit, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            try
            {
                if (WideDenied(cfg, wt, registry, "wide-run") is { } blocked) return blocked;
                var result = await engine.PreviewWideTableAsync(cfg, wt, Math.Clamp(limit ?? 20, 1, 100), ct);
                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(cfg, ex) });
            }
        });

        endpoints.MapPost("/api/wide-tables/{name}/deploy", async (HttpContext http, string name, bool? recreate, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            if (WideDenied(cfg, wt, registry, recreate == true ? "wide-recreate" : "wide-deploy") is { } blocked) return blocked;
            var report = await engine.DeployWideTableAsync(cfg, wt, recreate == true, ct);
            return Results.Ok(report);
        });

        endpoints.MapPost("/api/wide-tables/{name}/run", async (HttpContext http, string name, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            var wt = FindWideTable(cfg, name);
            if (wt is null)
            {
                return Results.NotFound(new { error = $"Wide table '{name}' not found." });
            }

            if (WideDenied(cfg, wt, registry, "wide-run") is { } blocked) return blocked;
            var report = await engine.ExecuteWideTableAsync(cfg, wt, ct);
            return Results.Ok(report);
        });

        endpoints.MapGet("/api/wide-tables/doris-status", async (HttpContext http, CancellationToken ct) =>
        {
            var cfg = RequestSnapshot(http).Config;
            try
            {
                if (!HasDoris(cfg)) return Conflict("plugin_capability_unsupported");
                var items = await engine.ListDorisMaterializedViewsAsync(cfg, ct);
                return Results.Ok(new { database = cfg.Doris.Database, items });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = SafeErrorMessage(cfg, ex) });
            }
        });

        endpoints.MapGet("/api/history/wide-tables", async (string? name, int? limit, CancellationToken ct) =>
        {
            await stateStore.InitializeAsync(ct);
            var rows = await stateStore.GetRecentWideTableReportsAsync(name, Math.Clamp(limit ?? 50, 1, 200), ct);
            return Results.Ok(rows);
        });

        // W3 zero-conflict registration: the collector is created once through the 07 hook (no-op when
        // that package is not integrated) and attached only when the engine has none yet.
        IRunDiagnosticsCollector? runDiagnostics = (engine as SyncEngineService)?.RunDiagnostics;
        CreateW3RunDiagnostics(timeProvider, ref runDiagnostics);
        if (engine is SyncEngineService syncEngine)
        {
            syncEngine.AttachRunDiagnostics(runDiagnostics);
            runDiagnostics = syncEngine.RunDiagnostics;
        }

        var w3Context = new WebApiRegistrationContext(
            endpoints,
            configStore,
            taskManager,
            engine,
            stateStore,
            registry,
            gateRegistry,
            sourceAdapters,
            dorisSink,
            timeProvider,
            enableV2Edit,
            runDiagnostics,
            RequestSnapshot,
            log);
        MapW3PreflightApi(w3Context);
        MapW3MappingApi(w3Context);
        MapW3RecoveryApi(w3Context);
        MapW3DiagnosticsApi(w3Context);
        MapW3ConsoleApi(w3Context);
    }

    // W3 per-package registration hooks. No accessibility modifier keeps them optional (the compiler
    // removes the calls when a package is not integrated), so any subset of packages compiles.
    static partial void CreateW3RunDiagnostics(TimeProvider? timeProvider, ref IRunDiagnosticsCollector? collector);
    static partial void MapW3PreflightApi(WebApiRegistrationContext ctx);
    static partial void MapW3MappingApi(WebApiRegistrationContext ctx);
    static partial void MapW3RecoveryApi(WebApiRegistrationContext ctx);
    static partial void MapW3DiagnosticsApi(WebApiRegistrationContext ctx);
    static partial void MapW3ConsoleApi(WebApiRegistrationContext ctx);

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

    private static string RedactSecret(string text, string? secret) =>
        string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "******", StringComparison.Ordinal);

    private static string SafeErrorMessage(LetheWakeConfig? cfg, Exception ex)
    {
        var message = ex.Message;
        if (cfg is not null)
        {
            foreach (var source in cfg.Sources.Values)
            {
                try
                {
                    var raw = CredentialResolver.ResolveConnectionString(source);
                    if (!string.IsNullOrEmpty(raw))
                    {
                        message = message.Replace(raw, "******", StringComparison.Ordinal);
                        message = RedactSecret(message, SourceConnectionStringParser.Parse(source.Kind, raw).Password);
                    }
                    else
                    {
                        message = RedactSecret(message,
                            SourceConnectionStringParser.Parse(source.Kind, source.ConnectionString).Password);
                    }
                }
                catch (Exception)
                {
                    // Missing or unreadable credentials cannot contribute a secret to the message.
                }
            }
            try
            {
                var (_, password) = CredentialResolver.ResolveDorisCredentials(cfg.Doris);
                message = RedactSecret(message, password);
            }
            catch (Exception)
            {
            }
            message = RedactSecret(message, cfg.Doris.Password);
            try
            {
                var webhook = CredentialResolver.ResolveWebhookUrl(cfg.Alerts);
                if (!string.IsNullOrEmpty(webhook))
                    message = message.Replace(webhook, "******", StringComparison.Ordinal);
            }
            catch (Exception)
            {
            }
        }
        return ConfigDocumentStore.MaskConnectionString(message);
    }

    private static TablePlan? TryPlan(LetheWakeConfig config, TableSyncConfig table)
    {
        try
        {
            return TablePlan.Create(config, table);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            // Keep invalid entries editable even if a source or its environment variable is absent.
            // The read model exposes PlanValid=false, never the raw exception or credential input.
            return null;
        }
    }

    private static TableSyncConfig? FindTable(LetheWakeConfig config, string name) =>
        config.Tables.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static WideTableConfig? FindWideTable(LetheWakeConfig config, string name) =>
        config.WideTables.FirstOrDefault(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public sealed record RunTaskRequest(string Action, string? TableName = null, string? PartitionDay = null)
    {
        public string? Language { get; init; }
    }
    public sealed record CreateDestinationRequest(bool Confirmed, string Token);
    public sealed record ConfirmScriptRequest(string MappingHash, bool ConfirmedApplied);
}

/// <summary>Frozen W3 registration surface shared by the per-package Web API partial hooks.</summary>
internal sealed record WebApiRegistrationContext(
    IEndpointRouteBuilder Endpoints,
    ConfigDocumentStore ConfigStore,
    WebTaskManager TaskManager,
    ISyncEngineService Engine,
    IStateStore StateStore,
    IConnectorRegistry Registry,
    IConnectorRegistry GateRegistry,
    IReadOnlyList<ISourceAdapter> SourceAdapters,
    IDorisSink? DorisSink,
    TimeProvider? TimeProvider,
    bool EnableV2Edit,
    IRunDiagnosticsCollector? RunDiagnostics,
    Func<HttpContext, HostConfiguration> RequestSnapshot,
    IDiagnosticLog? Log);

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var desktop = new WorkspaceHost(GetOption(args, "--workspace"), GetOption(args, "--config"),
            GetOption(args, "--plugins"), GetOption(args, "--cli"));
        var launch = args.Contains("--open-browser", StringComparer.OrdinalIgnoreCase);
        args = args.Where(x => !x.Equals("--open-browser", StringComparison.OrdinalIgnoreCase)).ToArray();
        do
        {
            var result = await RunProjectAsync(args, desktop, launch);
            launch = false;
            if (result != 0) return result;
        } while (desktop.Advance());
        return 0;
    }

    private static async Task<int> RunProjectAsync(string[] args, WorkspaceHost desktop, bool launch)
    {
        var configPath = desktop.PathName;
        var cliLang = Messages.Resolve(GetOption(args, "--lang"));
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine(Messages.Format(cliLang, "cli.config_not_found", Path.GetFullPath(configPath)));
            return 2;
        }

        HostConfiguration hostConfiguration;
        try
        {
            hostConfiguration = await HostConfiguration.ReadAsync(configPath, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine(Messages.Format(cliLang, "host.invalid",
                Messages.ExplainFailure(cliLang, ConfigDocumentStore.MaskConnectionString(ex.Message))));
            return 2;
        }
        var config = hostConfiguration.Config;
        var lang = Messages.Resolve(GetOption(args, "--lang"), config.Language);
        try
        {
            hostConfiguration.Validate();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine(Messages.Format(lang, "host.invalid",
                Messages.ExplainFailure(lang, ConfigDocumentStore.MaskConnectionString(ex.Message))));
            return 2;
        }

        var adapters = LetheWakeWebApp.BuildCompiledAdapters(out var compiledNames);
#if LETHEWAKE_SINK_DORIS
        using var dorisSink = new DorisStreamLoadSink();
#else
        IDorisSink? dorisSink = null;
#endif
#if LETHEWAKE_STORAGE_SQLITE
        var stateStore = new SqliteStateStore(config.StateDbPath);
#else
        throw new InvalidOperationException("No state store compiled.");
#endif
        using var notifier = new WebhookAlertNotifier();
        var fileLogger = new RollingFileLogger(config.Logging, baseFileName: "lethewake-web");
        using var external = LetheWake.PluginHost.PluginCatalog.Load(desktop.PluginPath);
        using var registry = ConnectorRegistry.Create(adapters, dorisSink, external);
        var engine = new SyncEngineService(registry, stateStore, notifier, fileLogger);

        var app = LetheWakeWebApp.Create(
            registry,
            args,
            config,
            engine,
            stateStore,
            compiledNames,
            adapters,
            dorisSink,
            notifier,
            configPath,
            fileLogger);
        desktop.Attach(app, registry, stateStore, args.Contains("--disable-v2-edit", StringComparer.OrdinalIgnoreCase));
        if (desktop.Managed)
        {
            app.Urls.Clear();
            app.Urls.Add(desktop.Address);
            app.Lifetime.ApplicationStarted.Register(() => desktop.Started(app, launch));
        }
        try
        {
            await app.RunAsync();
            return 0;
        }
        catch (Exception ex) when (IsListenFailure(ex))
        {
            Console.Error.WriteLine(Messages.Get(lang, "web.workspace.port_in_use"));
            return 2;
        }
    }

    private static bool IsListenFailure(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is IOException or SocketException ||
                current.GetType().Name == "AddressInUseException")
                return true;
        }
        return false;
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
