using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Notifications;
using LetheWake.Core.Planning;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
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

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("LetheWake.Tests")]

namespace LetheWake.Host.Cli;

internal static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
        var cliLang = GetOption(args, "--lang");
        var lang = Messages.Resolve(cliLang);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(lang);
            return 0;
        }

        var command = args[0].ToLowerInvariant();
        var configPath = GetOption(args, "--config") ?? "configs/lethewake.sample.json";
        var tableFilter = GetOption(args, "--table");

        if (command != "plugins" && !File.Exists(configPath))
        {
            Console.Error.WriteLine(Messages.Format(lang, "cli.config_not_found", Path.GetFullPath(configPath)));
            return 2;
        }

        HostConfiguration initial;
        try
        {
            initial = command == "plugins" ? new HostConfiguration(new LetheWakeConfig())
                : await HostConfiguration.ReadAsync(configPath, CancellationToken.None);
            if (command is "daemon" or "sync-full" or "sync-inc" or "inspect")
            {
                initial.Validate();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Messages.Format(lang, "host.invalid", Messages.ExplainFailure(lang, ex.Message)));
            return 2;
        }

        var config = initial.Config;

        // Re-resolve with config.Language (CLI --lang still takes top priority).
        lang = Messages.Resolve(cliLang, config.Language);

        string? diagnosticsOutPath = null;
        if ((command is "sync-full" or "sync-inc" or "inspect") &&
            !TryReadOptionalPathOption(args, "--diagnostics-out", out diagnosticsOutPath, out _))
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.outMissingValue"));
            return 2;
        }

        using var cts = new CancellationTokenSource();
        if (command == "daemon" && HasFlag(args, "--parent-stdin"))
        {
            // EOF also stops a managed daemon if its Web host exits unexpectedly.
            _ = Task.Run(async () =>
            {
                try { await Console.In.ReadLineAsync(cts.Token); }
                finally { if (!cts.IsCancellationRequested) await cts.CancelAsync(); }
            });
        }
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

#if LETHEWAKE_SINK_DORIS
        using var dorisSink = new DorisStreamLoadSink();
#else
        IDorisSink? dorisSink = null;
#endif

        var adapters = BuildEnabledSourceAdapters();
        using var plugins = LetheWake.PluginHost.PluginCatalog.Load(GetOption(args, "--plugins"));
        using var registry = ConnectorRegistry.Create(adapters, dorisSink, plugins);
        if (command == "plugins") return PluginCommand(args, lang, registry);

#if LETHEWAKE_STORAGE_SQLITE
        var stateStore = new SqliteStateStore(config.StateDbPath);
#else
        throw new InvalidOperationException("No state storage adapter is compiled into this LetheWake target build.");
#endif

        using var alertNotifier = new WebhookAlertNotifier();
        var fileLogger = new RollingFileLogger(config.Logging);
        var progress = command == "daemon" ? new DaemonProgress(initial) : null;
        IRunDiagnosticsCollector? runDiagnostics = null;
        CreateW3CliRunDiagnostics(config, ref runDiagnostics);
        var engine = new SyncEngineService(registry, stateStore, alertNotifier, fileLogger, progress: progress);
        engine.AttachRunDiagnostics(runDiagnostics);
        runDiagnostics = engine.RunDiagnostics;
        var heartbeatStore = new HeartbeatFileStore(HeartbeatFileStore.ResolveHeartbeatPath(config), fileLogger);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            fileLogger.Error("AppDomain unhandled fatal exception.", e.ExceptionObject as Exception);
        };

        var targets = SelectTables(config, tableFilter);
        if (command is not ("check" or "daemon" or "config" or "preflight" or "recovery" or "diagnostics")
            && targets.Count == 0 && !(command == "pending" && tableFilter is null))
        {
            Console.Error.WriteLine(Messages.Format(lang, "cli.no_tables", tableFilter ?? "*"));
            return 2;
        }

        var cliContext = new CliCommandContext(
            args, command, configPath, lang, initial, config, registry, engine, stateStore, targets, tableFilter,
            fileLogger, cts.Token, runDiagnostics);

        try
        {
            var w3Task = DispatchW3(cliContext);
            if (w3Task is not null)
            {
                return await w3Task;
            }

            var commandExitCode = command switch
            {
                "config" => await MigrateAsync(args, lang, initial, registry, stateStore, cts.Token),
                "check" when config.DocumentV2 is not null => await CheckConnectionsAsync(lang, config, registry, cts.Token),
                "check" => await RunCheckAsync(lang, config, adapters, dorisSink!, cts.Token),
                "pending" when HasFlag(args, "--all-mappings") =>
                    await AllPendingAsync(args, lang, config, stateStore, cts.Token),
                "pending" => await ListPendingAsync(lang, config, targets, tableFilter, stateStore, cts.Token),
                "confirm-script" => await ConfirmScriptAsync(lang, config, targets, stateStore, args, fileLogger, cts.Token),
                "describe" => await RunDescribeAsync(lang, engine, config, registry, targets, HasFlag(args, "--ddl"), cts.Token),
                "preview" => await RunPreviewAsync(lang, engine, config, targets, GetIntOption(args, "--limit", 20), cts.Token),
                "sync-full" => await RunSyncAsync(lang, engine, fileLogger, config, targets, SyncMode.Full, cts.Token),
                "sync-inc" => await RunSyncAsync(lang, engine, fileLogger, config, targets, SyncMode.Incremental, cts.Token),
                "inspect" => await RunInspectAsync(lang, engine, fileLogger, config, targets, HasFlag(args, "--heal") ? true : HasFlag(args, "--no-heal") ? false : null, cts.Token),
                "daemon" => await RunDaemonAsync(cliLang, engine, fileLogger, heartbeatStore, stateStore, progress!,
                    new DaemonConfiguration(initial) { Registry = registry }, configPath, tableFilter,
                    GetIntOption(args, "--interval-seconds", 60), GetIntOption(args, "--inspect-minutes", 30), cts.Token),
                _ => UnknownCommand(lang, command)
            };
            if (diagnosticsOutPath is not null && commandExitCode is 0 or 1 && !cts.IsCancellationRequested)
            {
                await TryExportRunDiagnosticsReportAsync(lang, fileLogger, runDiagnostics, config, tableFilter,
                    diagnosticsOutPath);
            }

            return commandExitCode;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine(Messages.Get(lang, "cli.cancelled"));
            return 130;
        }
        catch (Exception ex)
        {
            fileLogger.Error($"Unhandled fatal exception while executing command '{command}'.", ex);
            Console.Error.WriteLine(Messages.Format(lang, "cli.fatal_error", ex.Message));
            return 1;
        }
    }

    /// <summary>Dispatches the four W3 command families through their zero-conflict partial hooks.</summary>
    internal static Task<int>? DispatchW3(CliCommandContext ctx)
    {
        Task<int>? task = null;
        switch (ctx.Command.ToLowerInvariant())
        {
            case "preflight":
                TryDispatchW3Preflight(ctx, ref task);
                break;
            case "mapping":
                TryDispatchW3Mapping(ctx, ref task);
                break;
            case "recovery":
                TryDispatchW3Recovery(ctx, ref task);
                break;
            case "diagnostics":
                TryDispatchW3Diagnostics(ctx, ref task);
                break;
        }

        return task;
    }

    // W3 per-package hooks. No accessibility modifier keeps them optional (the compiler removes
    // the calls when a package is not integrated), so any subset of packages compiles.
    static partial void CreateW3CliRunDiagnostics(LetheWakeConfig config, ref IRunDiagnosticsCollector? collector);
    static partial void TryDispatchW3Preflight(CliCommandContext ctx, ref Task<int>? task);
    static partial void TryDispatchW3Mapping(CliCommandContext ctx, ref Task<int>? task);
    static partial void TryDispatchW3Recovery(CliCommandContext ctx, ref Task<int>? task);
    static partial void TryDispatchW3Diagnostics(CliCommandContext ctx, ref Task<int>? task);

    private static IReadOnlyList<ISourceAdapter> BuildEnabledSourceAdapters()
    {
        var list = new List<ISourceAdapter>();
#if LETHEWAKE_SOURCE_ORACLE
        list.Add(new OracleSourceAdapter());
#endif
#if LETHEWAKE_SOURCE_MYSQL
        list.Add(new MySqlSourceAdapter());
#endif
        return list;
    }

    private static async Task<int> ListPendingAsync(AppLanguage lang, LetheWakeConfig config,
        IReadOnlyList<TableSyncConfig> tables, string? tableFilter, IStateStore store, CancellationToken ct)
    {
        await store.InitializeAsync(ct);
        var journal = (IRecoveryStore)store;
        foreach (var entry in await journal.ListCheckpointsAsync(config.ProjectName, ct))
        {
            if (entry.PipelineId is null && (tableFilter is null || entry.Name.Equals(tableFilter, StringComparison.OrdinalIgnoreCase)))
                Console.WriteLine(Messages.Format(lang, "host.legacyUnmapped", entry.Name));
        }
        foreach (var table in tables)
        {
            var plan = TablePlan.Create(config, table);
            var pending = await journal.GetPendingAsync(plan.Identity, ct);
            var batches = await journal.GetOpenBatchesAsync(plan.Identity, ct);
            Console.WriteLine(Messages.Format(lang, "host.pending", table.Name, plan.PipelineId, plan.MappingHash, pending.Count + batches.Count));
            foreach (var batch in batches)
            {
                Console.WriteLine(Messages.Format(lang, "host.batch", batch.Label, batch.Stage, batch.ExpectedRows,
                    batch.Receipt?.LoadedRows?.ToString() ?? "?", batch.Receipt?.State.ToString() ?? "?"));
            }
            foreach (var operation in pending)
            {
                Console.WriteLine(Messages.Format(lang, "host.pendingItem", operation.Id, operation.Kind, operation.State, operation.Name));
            }
        }

        return 0;
    }

    private static async Task<int> ConfirmScriptAsync(AppLanguage lang, LetheWakeConfig config,
        IReadOnlyList<TableSyncConfig> tables, IStateStore store, string[] args, IDiagnosticLog log, CancellationToken ct)
    {
        var operation = GetOption(args, "--operation");
        var mapping = GetOption(args, "--mapping");
        if (tables.Count != 1 || string.IsNullOrWhiteSpace(GetOption(args, "--table")) ||
            string.IsNullOrWhiteSpace(operation) || string.IsNullOrWhiteSpace(mapping) || !HasFlag(args, "--confirm-applied"))
        {
            Console.Error.WriteLine(Messages.Get(lang, "host.reviewUsage"));
            return 2;
        }

        try
        {
            await ManualScriptReview.ConfirmAppliedAsync(store, config, tables[0], operation, mapping, true, ct);
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(Messages.Format(lang, "host.reviewRejected", ex.Message));
            return 2;
        }

        var msg = Messages.Format(lang, "host.reviewed", tables[0].Name, operation);
        Console.WriteLine(msg);
        log.Info(msg);
        return 0;
    }

    private static async Task<int> RunCheckAsync(
        AppLanguage lang,
        LetheWakeConfig config,
        IReadOnlyList<ISourceAdapter> adapters,
        IDorisSink dorisSink,
        CancellationToken ct)
    {
        var adapterMap = adapters.ToDictionary(a => a.Kind);
        var allOk = true;

        foreach (var (name, src) in config.Sources)
        {
            if (!adapterMap.TryGetValue(src.Kind, out var adapter))
            {
                allOk = false;
                Console.Error.WriteLine(Messages.Format(lang, "check.source_missing_adapter", name, src.Kind));
                continue;
            }

            try
            {
                await adapter.TestConnectionAsync(src, ct);
                Console.WriteLine(Messages.Format(lang, "check.source_ok", name, src.Kind));
            }
            catch (Exception ex)
            {
                allOk = false;
                Console.Error.WriteLine(Messages.Format(lang, "check.source_fail", name, src.Kind, ex.Message));
            }
        }

        try
        {
            await dorisSink.TestConnectionAsync(config.Doris, ct);
            Console.WriteLine(Messages.Format(lang, "check.doris_ok", config.Doris.QueryHost, config.Doris.QueryPort, config.Doris.Database));
        }
        catch (Exception ex)
        {
            allOk = false;
            Console.Error.WriteLine(Messages.Format(lang, "check.doris_fail", ex.Message));
        }

        return allOk ? 0 : 1;
    }

    private static async Task<int> RunDescribeAsync(
        AppLanguage lang,
        ISyncEngineService engine,
        LetheWakeConfig config,
        IConnectorRegistry registry,
        IReadOnlyList<TableSyncConfig> tables,
        bool printDdl,
        CancellationToken ct)
    {
        var exitCode = 0;
        foreach (var table in tables)
        {
            try
            {
                if (printDdl) PlanCompiler.Require(config, table, registry, "ddl");
                var schema = await engine.DescribeTableAsync(config, table, ct);
                Console.WriteLine(Messages.Format(
                    lang,
                    "describe.ok",
                    table.Name,
                    schema.SchemaName ?? "default",
                    schema.TableName,
                    schema.Columns.Count,
                    schema.Fingerprint));

                foreach (var col in schema.Columns)
                {
                    var pkTag = col.IsPrimaryKey ? " [PK]" : string.Empty;
                    var nullTag = col.Nullable ? "NULL" : "NOT NULL";
                    Console.WriteLine($"  - {col.Name}: {col.NativeType} -> {col.CanonicalType} ({nullTag}){pkTag}");
                }

                if (printDdl)
                {
                    Console.WriteLine();
                    Console.WriteLine(PlanCompiler.Ddl(config, table, schema, registry));
                    Console.WriteLine();
                }
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Console.Error.WriteLine(Messages.Format(lang, "describe.fail", table.Name, ex.Message));
            }
        }

        return exitCode;
    }

    private static async Task<int> RunPreviewAsync(
        AppLanguage lang,
        ISyncEngineService engine,
        LetheWakeConfig config,
        IReadOnlyList<TableSyncConfig> tables,
        int limit,
        CancellationToken ct)
    {
        var exitCode = 0;
        foreach (var table in tables)
        {
            try
            {
                var report = await engine.PreviewTableAsync(config, table, limit, ct);
                Console.WriteLine(Messages.Format(
                    lang,
                    "preview.ok",
                    report.TableName,
                    report.Rows.Count,
                    report.Columns.Count,
                    report.SchemaFingerprint));
                Console.WriteLine(Messages.Format(lang, "preview.columns", string.Join(", ", report.Columns)));
                foreach (var row in report.Rows)
                {
                    var printable = row.EncodedPayload.Replace("\u0001", " | ").Replace("\u0002", string.Empty);
                    Console.WriteLine($"  #{row.RowNumber}: {printable}");
                }
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Console.Error.WriteLine(Messages.Format(lang, "preview.fail", table.Name, ex.Message));
            }
        }

        return exitCode;
    }

    private static async Task<int> RunSyncAsync(
        AppLanguage lang,
        ISyncEngineService engine,
        RollingFileLogger logger,
        LetheWakeConfig config,
        IReadOnlyList<TableSyncConfig> tables,
        SyncMode mode,
        CancellationToken ct,
        DaemonProgress? progress = null,
        IStateStore? stateStore = null)
    {
        var exitCode = 0;
        var modeLabel = Messages.Get(lang, $"sync.mode.{mode}");
        foreach (var table in tables)
        {
            var startMsg = table.TargetName is null
                ? Messages.Format(lang, "sync.starting", modeLabel, table.Name, table.TargetTable)
                : Messages.Format(lang, "plugins.starting", modeLabel, table.Name, table.TargetName, table.TargetTable);
            Console.WriteLine(startMsg);
            logger.Info(startMsg);

            progress?.Begin(table.Name, "sync");
            var report = await engine.RunTableSyncAsync(config, table, mode, ct);
            if (progress is not null)
            {
                SyncWatermark? position = null;
                if (stateStore is IRecoveryStore recovery)
                {
                    position = await recovery.GetCheckpointAsync(TablePlan.Create(config, table).Identity, ct);
                }

                progress.Finish(table.Name, report.Succeeded ? null : "sync_failed", position);
            }
            var elapsed = (report.FinishedAtUtc - report.StartedAtUtc).TotalSeconds.ToString("F2");

            if (report.Verification is { } check)
                Console.WriteLine(Messages.Get(lang, "web.audit." + check.State));
            if (report.Succeeded)
            {
                var okMsg = Messages.Format(
                    lang,
                    "sync.ok",
                    table.Name,
                    report.RowsRead,
                    report.RowsLoaded,
                    report.BatchesSent,
                    report.BytesSent,
                    elapsed);
                Console.WriteLine(okMsg);
                logger.Info(okMsg);
                if (table.Transforms.Count != 0)
                    Console.WriteLine(Messages.Format(lang, "plugins.counts", report.RowsSkippedByTransform, report.RowsEmitted, report.RowsVerified));
            }
            else
            {
                exitCode = 1;
                var errMsg = Messages.Format(lang, "sync.fail", table.Name, Messages.ExplainFailure(lang, report.ErrorMessage));
                Console.Error.WriteLine(errMsg);
                logger.Error(errMsg);
                await WriteFailureDetailAsync(lang, engine, config, table, report.ErrorMessage,
                    mode == SyncMode.Full ? PreflightOperation.SyncFull : PreflightOperation.SyncIncremental, logger, ct);
            }
        }

        return exitCode;
    }

    private static async Task<int> RunInspectAsync(
        AppLanguage lang,
        ISyncEngineService engine,
        RollingFileLogger logger,
        LetheWakeConfig config,
        IReadOnlyList<TableSyncConfig> tables,
        bool? autoHealOverride,
        CancellationToken ct,
        DaemonProgress? progress = null)
    {
        var exitCode = 0;
        foreach (var table in tables)
        {
            var startMsg = Messages.Format(lang, "inspect.starting", table.Name);
            Console.WriteLine(startMsg);
            logger.Info(startMsg);

            progress?.Begin(table.Name, "inspect");
            var report = await engine.RunInspectionAsync(config, table, autoHealOverride, ct);
            var success = report.Succeeded && report.ColdReport?.Succeeded != false;
            progress?.Finish(table.Name, success ? null : "inspection_failed", skipped: report.Skipped);
            if (!success)
            {
                exitCode = 1;
            }

            var inspectOperation = (autoHealOverride ?? config.Inspection.AutoHealOnMismatch)
                ? PreflightOperation.InspectAutoHeal
                : PreflightOperation.InspectReadOnly;
            if (report.ColdReport is { } cold)
            {
                PrintInspection(lang, logger, cold);
                if (!cold.Succeeded)
                    await WriteFailureDetailAsync(lang, engine, config, table, cold.ErrorMessage, inspectOperation, logger, ct);
            }

            PrintInspection(lang, logger, report);
            if (!report.Succeeded)
                await WriteFailureDetailAsync(lang, engine, config, table, report.ErrorMessage, inspectOperation, logger, ct);
        }

        return exitCode;
    }

    private static void PrintInspection(AppLanguage lang, IDiagnosticLog logger, InspectionReport report)
    {
        var name = report.IsCold ? $"{report.TableName} · {Messages.Get(lang, "web.ui.cold")}" : report.TableName;
        if (!report.Succeeded)
        {
            var error = Messages.Format(lang, "inspect.fail", name, Messages.ExplainFailure(lang, report.ErrorMessage));
            Console.Error.WriteLine(error);
            logger.Error(error);
        }
        else if (report.Skipped)
        {
            Write(Messages.Format(lang, "host.skipped", name));
            return;
        }
        else
        {
            Write(Messages.Format(lang, "inspect.ok", name, report.FromDay.ToString("yyyy-MM-dd"),
                report.ToDay.ToString("yyyy-MM-dd"), report.Mismatches.Count, report.HealedPartitions.Count));
        }

        if (report.HealedPartitions.Count > 0)
        {
            var verified = report.VerifiedPartitions?.Count ?? 0;
            Write(Messages.Format(lang, "host.verified", verified, report.HealedPartitions.Count - verified));
        }

        foreach (var diff in report.Mismatches)
        {
            var reason = Messages.Get(lang, $"diff.{diff.Reason}");
            if (report.HealedPartitions.Contains(diff.PartitionDay))
            {
                reason = $"{Messages.Get(lang, "web.ui.preHeal")} · {reason}";
            }

            Write(Messages.Format(lang, "inspect.diff_line", diff.PartitionDay.ToString("yyyy-MM-dd"),
                reason, diff.SourceRowCount, diff.TargetRowCount, diff.SourceChecksum?.ToString() ?? "-",
                diff.TargetChecksum?.ToString() ?? "-"));
        }

        void Write(string line)
        {
            Console.WriteLine(line);
            logger.Info(line);
        }
    }

    private static async Task<int> RunDaemonAsync(
        string? cliLang,
        ISyncEngineService engine,
        RollingFileLogger logger,
        IHeartbeatStore heartbeatStore,
        IStateStore stateStore,
        DaemonProgress progress,
        DaemonConfiguration configuration,
        string configPath,
        string? tableFilter,
        int incIntervalSeconds,
        int inspectIntervalMinutes,
        CancellationToken ct)
    {
        var effectiveInterval = Math.Max(5, incIntervalSeconds);
        var lang = Messages.Resolve(cliLang, configuration.Active.Config.Language);
        var count = SelectTables(configuration.Active.Config, tableFilter).Count;
        var startMsg = Messages.Format(lang, "daemon.started", count, effectiveInterval, inspectIntervalMinutes);
        Console.WriteLine(startMsg);
        logger.Info(startMsg);

        var nextInspectAt = DateTimeOffset.UtcNow.AddMinutes(inspectIntervalMinutes);
        Task audit = Task.CompletedTask;
        var attempted = new Dictionary<string,DateTimeOffset>();
        async Task CompareOne(LetheWakeConfig snapshot, IReadOnlyList<TableSyncConfig> items)
        {
            if (engine is not SyncEngineService concrete) return;
            foreach (var item in items)
            {
                var policy = item.Verification ?? new VerificationPolicy();
                if (policy.Mode == VerificationMode.ReceiptOnly ||
                    !LetheWake.Core.Reconciliation.FullAudit.InWindow(policy, DateTimeOffset.UtcNow)) continue;
                try
                {
                    var last = LetheWake.Core.Reconciliation.FullAudit.Latest(snapshot,item);
                    if (last != null && DateTimeOffset.UtcNow - last.Finished < TimeSpan.FromHours(policy.IntervalHours)) continue;
                    if (attempted.TryGetValue(item.Name,out var start) && DateTimeOffset.UtcNow - start < TimeSpan.FromMinutes(5)) continue;
                    attempted[item.Name] = DateTimeOffset.UtcNow;
                    var result = await concrete.Audit.RunAsync(snapshot,item,ct);
                    logger.Info($"audit_complete id={result.RunId} status={result.State}");
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    logger.Info($"audit_unavailable type={error.GetType().Name}");
                }
            }
        }
        using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatPath = HeartbeatFileStore.ResolveHeartbeatPath(configuration.Active.Config);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(heartbeatPath))!);
        using var owner = new FileStream(heartbeatPath + ".daemon.lock", FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        var pump = progress.PumpAsync(heartbeatStore, logger, pumpStop.Token);
        string? fault = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Use exactly one config snapshot for both phases, even when Web saves mid-cycle.
                await configuration.ReloadAsync(configPath, logger, ct);
                progress.UpdateConfiguration(configuration);
                var config = configuration.Active.Config;
                lang = Messages.Resolve(cliLang, config.Language);
                var tables = SelectTables(config, tableFilter);

                var syncRc = await RunSyncAsync(lang, engine, logger, config, tables.Where(t => t.StrategyId != "full").ToArray(),
                    SyncMode.Incremental, ct, progress, stateStore);
                var inspectRc = 0;
                if (DateTimeOffset.UtcNow >= nextInspectAt)
                {
                    inspectRc = await RunInspectAsync(lang, engine, logger, config, tables, null, ct, progress);
                    nextInspectAt = DateTimeOffset.UtcNow.AddMinutes(inspectIntervalMinutes);
                }

                var failure = syncRc == 0 && inspectRc == 0 ? null : $"cycle_failed(syncRc={syncRc}, inspectRc={inspectRc})";
                progress.CompleteCycle(failure);
                if (audit.IsCompleted)
                {
                    await audit;
                    audit = Task.Run(() => CompareOne(config,tables));
                }
                await Task.Delay(TimeSpan.FromSeconds(effectiveInterval), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown. The final snapshot is published after the timer has drained.
        }
        catch (Exception ex)
        {
            fault = ex.GetType().Name;
            throw;
        }
        finally
        {
            await pumpStop.CancelAsync();
            await audit;
            await pump;
            await progress.PublishAsync(heartbeatStore, logger, CancellationToken.None,
                fault is null ? "Stopped" : "Crashed", fault);
        }

        var stopMsg = Messages.Get(lang, "daemon.stopped");
        Console.WriteLine(stopMsg);
        logger.Info(stopMsg);
        return 0;
    }

    private static List<TableSyncConfig> SelectTables(LetheWakeConfig config, string? tableFilter)
    {
        if (string.IsNullOrWhiteSpace(tableFilter))
        {
            return config.Tables;
        }

        return config.Tables
            .Where(t => t.Name.Equals(tableFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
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

    private static int GetIntOption(string[] args, string name, int fallback)
    {
        var raw = GetOption(args, name);
        return int.TryParse(raw, out var value) ? value : fallback;
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
    }

    private static int UnknownCommand(AppLanguage lang, string command)
    {
        Console.Error.WriteLine(Messages.Format(lang, "cli.unknown_command", command));
        PrintUsage(lang);
        return 2;
    }

    private static string? FailureCode(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return null;
        }

        var value = errorMessage.Trim();
        var colon = value.IndexOf(':');
        if (colon >= 0)
        {
            value = value[..colon].Trim();
        }

        if (value.Length is < 2 or > 96 || !char.IsAsciiLetter(value[0]))
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))
            {
                return null;
            }
        }

        return value;
    }

    /// <summary>
    /// Add the machine code, exact table, localized reason and safe next step after an existing
    /// CLI failure line. The original CLI text/exit code is preserved; every new token comes
    /// from the shared Messages catalog and any error-message detail stays where it already was.
    /// </summary>
    private static async Task WriteFailureDetailAsync(
        AppLanguage lang,
        ISyncEngineService engine,
        LetheWakeConfig config,
        TableSyncConfig table,
        string? errorMessage,
        PreflightOperation operation,
        RollingFileLogger logger,
        CancellationToken ct)
    {
        var code = FailureCode(errorMessage);
        if (code is null)
        {
            return;
        }

        var catalog = Messages.GetCatalog(AppLanguage.ZhCn);
        var preflightCode = catalog.ContainsKey("preflight.code." + code);
        PreflightReport? report = null;
        if (engine is SyncEngineService sync && preflightCode)
        {
            try
            {
                report = await sync.PreflightAsync(config, table, operation, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The original report already explains the failure; never mask it with a
                // secondary display-only preflight.
                report = null;
            }
        }

        PreflightCheckItem? match = null;
        if (report is not null)
        {
            match = report.Checks.FirstOrDefault(c =>
                        string.Equals(c.Code, code, StringComparison.Ordinal) && c.BlocksOperation)
                    ?? report.Checks.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.Ordinal));
        }

        string? nextCode = null;
        string? nextKey = null;
        if (!string.IsNullOrWhiteSpace(match?.NextStepCode))
        {
            const string prefix = "preflight.next.";
            var raw = match!.NextStepCode!.Trim();
            nextCode = raw.StartsWith(prefix, StringComparison.Ordinal) ? raw[prefix.Length..] : raw;
            var key = prefix + nextCode;
            if (catalog.ContainsKey(key))
            {
                nextKey = key;
            }
        }

        if (nextKey is null && catalog.ContainsKey("preflight.next." + code))
        {
            nextCode = code;
            nextKey = "preflight.next." + code;
        }

        var reasonKey = preflightCode
            ? "preflight.code." + code
            : catalog.ContainsKey("error." + code) ? "error." + code : null;
        var reason = reasonKey is null ? null : Messages.Get(lang, reasonKey);
        var next = nextKey is null ? null : Messages.Get(lang, nextKey);
        if (next is null && reasonKey is not null && reasonKey.StartsWith("error.", StringComparison.Ordinal))
        {
            next = reason;
        }
        var headline = $"[{code}] table={table.Name} targetTable={table.TargetTable} " +
            $"nextStepCode={nextCode ?? "-"} nextStepKey={nextKey ?? "-"}";
        Console.Error.WriteLine(headline);
        logger.Error(headline);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            Console.Error.WriteLine(reason);
            logger.Error(reason);
        }

        if (!string.IsNullOrWhiteSpace(next))
        {
            Console.Error.WriteLine(next);
            logger.Error(next);
        }
    }

    private static void PrintUsage(AppLanguage lang)
    {
        var enabledSources = new List<string>();
#if LETHEWAKE_SOURCE_ORACLE
        enabledSources.Add("Oracle");
#endif
#if LETHEWAKE_SOURCE_MYSQL
        enabledSources.Add("MySql");
#endif
        var sourcesText = enabledSources.Count > 0 ? string.Join(", ", enabledSources) : Messages.Get(lang, "cli.none");

        Console.WriteLine(Messages.Get(lang, "cli.banner"));
        Console.WriteLine(Messages.Format(lang, "cli.compiled_targets", sourcesText));
        Console.WriteLine();
        Console.WriteLine(Messages.Get(lang, "cli.usage"));
        Console.WriteLine(Messages.Get(lang, "host.reviewUsage"));
        Console.WriteLine(Messages.Get(lang, "plugins.help"));
    }
}

/// <summary>Frozen W3 registration surface shared by the per-package CLI partial hooks.</summary>
internal sealed record CliCommandContext(
    string[] Args,
    string Command,
    string ConfigPath,
    AppLanguage Language,
    HostConfiguration Initial,
    LetheWakeConfig Config,
    IConnectorRegistry Registry,
    SyncEngineService Engine,
    IStateStore StateStore,
    IReadOnlyList<TableSyncConfig> Targets,
    string? TableFilter,
    RollingFileLogger FileLogger,
    CancellationToken CancellationToken,
    IRunDiagnosticsCollector? RunDiagnostics);
