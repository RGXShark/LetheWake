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

namespace LetheWake.Host.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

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

        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine(Messages.Format(lang, "cli.config_not_found", Path.GetFullPath(configPath)));
            return 2;
        }

        var configJson = await File.ReadAllTextAsync(configPath);
        var config = JsonSerializer.Deserialize<LetheWakeConfig>(configJson, s_jsonOptions)
            ?? throw new InvalidOperationException(Messages.Get(lang, "cli.config_invalid"));

        // Re-resolve with config.Language (CLI --lang still takes top priority).
        lang = Messages.Resolve(cliLang, config.Language);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

#if LETHEWAKE_SINK_DORIS
        using var dorisSink = new DorisStreamLoadSink();
#else
        throw new InvalidOperationException("No sink adapter is compiled into this LetheWake target build.");
#endif

        var adapters = BuildEnabledSourceAdapters();

#if LETHEWAKE_STORAGE_SQLITE
        var stateStore = new SqliteStateStore(config.StateDbPath);
#else
        throw new InvalidOperationException("No state storage adapter is compiled into this LetheWake target build.");
#endif

        using var alertNotifier = new WebhookAlertNotifier();
        var fileLogger = new RollingFileLogger(config.Logging);
        var engine = new SyncEngineService(adapters, dorisSink, stateStore, alertNotifier, fileLogger);
        var heartbeatStore = new HeartbeatFileStore(HeartbeatFileStore.ResolveHeartbeatPath(config));

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            fileLogger.Error("AppDomain unhandled fatal exception.", e.ExceptionObject as Exception);
        };

        var targets = SelectTables(config, tableFilter);
        if (command != "check" && targets.Count == 0)
        {
            Console.Error.WriteLine(Messages.Format(lang, "cli.no_tables", tableFilter ?? "*"));
            return 2;
        }

        try
        {
            return command switch
            {
                "check" => await RunCheckAsync(lang, config, adapters, dorisSink, cts.Token),
                "describe" => await RunDescribeAsync(lang, engine, config, targets, HasFlag(args, "--ddl"), cts.Token),
                "preview" => await RunPreviewAsync(lang, engine, config, targets, GetIntOption(args, "--limit", 20), cts.Token),
                "sync-full" => await RunSyncAsync(lang, engine, fileLogger, config, targets, SyncMode.Full, cts.Token),
                "sync-inc" => await RunSyncAsync(lang, engine, fileLogger, config, targets, SyncMode.Incremental, cts.Token),
                "inspect" => await RunInspectAsync(lang, engine, fileLogger, config, targets, HasFlag(args, "--heal") ? true : HasFlag(args, "--no-heal") ? false : null, cts.Token),
                "daemon" => await RunDaemonAsync(lang, engine, fileLogger, heartbeatStore, config, targets, GetIntOption(args, "--interval-seconds", 60), GetIntOption(args, "--inspect-minutes", 30), cts.Token),
                _ => UnknownCommand(lang, command)
            };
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
        IReadOnlyList<TableSyncConfig> tables,
        bool printDdl,
        CancellationToken ct)
    {
        var exitCode = 0;
        foreach (var table in tables)
        {
            try
            {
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
                    Console.WriteLine(DorisSqlWriter.WriteCreateTableDdl(config.Doris.Database, table, schema));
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
        CancellationToken ct)
    {
        var exitCode = 0;
        var modeLabel = Messages.Get(lang, $"sync.mode.{mode}");
        foreach (var table in tables)
        {
            var startMsg = Messages.Format(lang, "sync.starting", modeLabel, table.Name, table.TargetTable);
            Console.WriteLine(startMsg);
            logger.Info(startMsg);

            var report = await engine.RunTableSyncAsync(config, table, mode, ct);
            var elapsed = (report.FinishedAtUtc - report.StartedAtUtc).TotalSeconds.ToString("F2");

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
            }
            else
            {
                exitCode = 1;
                var errMsg = Messages.Format(lang, "sync.fail", table.Name, report.ErrorMessage);
                Console.Error.WriteLine(errMsg);
                logger.Error(errMsg);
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
        CancellationToken ct)
    {
        var exitCode = 0;
        foreach (var table in tables)
        {
            var startMsg = Messages.Format(lang, "inspect.starting", table.Name);
            Console.WriteLine(startMsg);
            logger.Info(startMsg);

            var report = await engine.RunInspectionAsync(config, table, autoHealOverride, ct);

            if (!report.Succeeded)
            {
                exitCode = 1;
                var errMsg = Messages.Format(lang, "inspect.fail", table.Name, report.ErrorMessage);
                Console.Error.WriteLine(errMsg);
                logger.Error(errMsg);
                continue;
            }

            var okMsg = Messages.Format(
                lang,
                "inspect.ok",
                table.Name,
                report.FromDay.ToString("yyyy-MM-dd"),
                report.ToDay.ToString("yyyy-MM-dd"),
                report.Mismatches.Count,
                report.HealedPartitions.Count);
            Console.WriteLine(okMsg);
            logger.Info(okMsg);

            foreach (var diff in report.Mismatches)
            {
                var reasonLabel = Messages.Get(lang, $"diff.{diff.Reason}");
                var line = Messages.Format(
                    lang,
                    "inspect.diff_line",
                    diff.PartitionDay.ToString("yyyy-MM-dd"),
                    reasonLabel,
                    diff.SourceRowCount,
                    diff.TargetRowCount,
                    diff.SourceChecksum?.ToString() ?? "-",
                    diff.TargetChecksum?.ToString() ?? "-");
                Console.WriteLine(line);
                logger.Info(line);
            }
        }

        return exitCode;
    }

    private static async Task<int> RunDaemonAsync(
        AppLanguage lang,
        ISyncEngineService engine,
        RollingFileLogger logger,
        IHeartbeatStore heartbeatStore,
        LetheWakeConfig config,
        IReadOnlyList<TableSyncConfig> tables,
        int incIntervalSeconds,
        int inspectIntervalMinutes,
        CancellationToken ct)
    {
        var effectiveInterval = Math.Max(5, incIntervalSeconds);
        var startedAt = DateTimeOffset.UtcNow;
        long cycleCount = 0;
        var consecutiveFailures = 0;
        string? lastError = null;

        var startMsg = Messages.Format(lang, "daemon.started", tables.Count, effectiveInterval, inspectIntervalMinutes);
        Console.WriteLine(startMsg);
        logger.Info(startMsg);

        await TryWriteHeartbeatAsync(heartbeatStore, logger, config.ProjectName, startedAt, "Running", cycleCount, consecutiveFailures, lastError, effectiveInterval, ct);

        var nextInspectAt = DateTimeOffset.UtcNow.AddMinutes(inspectIntervalMinutes);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var syncRc = await RunSyncAsync(lang, engine, logger, config, tables, SyncMode.Incremental, ct);
                var inspectRc = 0;

                if (DateTimeOffset.UtcNow >= nextInspectAt)
                {
                    inspectRc = await RunInspectAsync(lang, engine, logger, config, tables, autoHealOverride: null, ct);
                    nextInspectAt = DateTimeOffset.UtcNow.AddMinutes(inspectIntervalMinutes);
                }

                cycleCount++;
                if (syncRc == 0 && inspectRc == 0)
                {
                    consecutiveFailures = 0;
                    lastError = null;
                }
                else
                {
                    consecutiveFailures++;
                    lastError = $"cycle_failed(syncRc={syncRc}, inspectRc={inspectRc})";
                }

                await TryWriteHeartbeatAsync(heartbeatStore, logger, config.ProjectName, startedAt, "Running", cycleCount, consecutiveFailures, lastError, effectiveInterval, ct);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(effectiveInterval), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            await TryWriteHeartbeatAsync(heartbeatStore, logger, config.ProjectName, startedAt, "Stopped", cycleCount, consecutiveFailures, lastError, effectiveInterval, CancellationToken.None);

            var stopMsg = Messages.Get(lang, "daemon.stopped");
            Console.WriteLine(stopMsg);
            logger.Info(stopMsg);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await TryWriteHeartbeatAsync(heartbeatStore, logger, config.ProjectName, startedAt, "Crashed", cycleCount, consecutiveFailures + 1, ex.Message, effectiveInterval, CancellationToken.None);
            throw;
        }
    }

    private static async Task TryWriteHeartbeatAsync(
        IHeartbeatStore heartbeatStore,
        RollingFileLogger logger,
        string projectName,
        DateTimeOffset startedAt,
        string state,
        long cycleCount,
        int consecutiveFailures,
        string? lastError,
        int intervalSeconds,
        CancellationToken ct)
    {
        try
        {
            var beat = new DaemonHeartbeat(
                ProjectName: projectName,
                ProcessId: Environment.ProcessId,
                MachineName: Environment.MachineName,
                StartedAtUtc: startedAt,
                LastBeatUtc: DateTimeOffset.UtcNow,
                State: state,
                CycleCount: cycleCount,
                ConsecutiveFailures: consecutiveFailures,
                LastError: lastError,
                IntervalSeconds: intervalSeconds);
            await heartbeatStore.WriteAsync(beat, ct);
        }
        catch (Exception ex)
        {
            logger.Error("Failed to write daemon heartbeat snapshot.", ex);
        }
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
    }
}
