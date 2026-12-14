using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Notifications;
using LetheWake.Core.Security;

namespace LetheWake.Host.Watchdog;

internal static class Program
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // Never bind connection, pipeline or plugin options here. A new provider (or an
    // invalid pipeline) must not prevent the independent monitor from reporting it.
    private sealed record MonitorSettings
    {
        public int FormatVersion { get; init; } = 1;
        public string ProjectName { get; init; } = "lethewake";
        public string? Language { get; init; }
        public string StateDbPath { get; init; } = "lethewake.state.db";
        public LoggingConfig Logging { get; init; } = new();
        public AlertConfig Alerts { get; init; } = new();
        public WatchdogConfig Watchdog { get; init; } = new();
    }

    private static async Task<LetheWakeConfig> ReadMonitorSettingsAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        var settings = await JsonSerializer.DeserializeAsync<MonitorSettings>(stream, s_jsonOptions, ct);
        if (settings is null || settings.FormatVersion is not (1 or 2) ||
            string.IsNullOrWhiteSpace(settings.ProjectName) || string.IsNullOrWhiteSpace(settings.StateDbPath) ||
            settings.Logging is null || settings.Alerts is null || settings.Watchdog is null ||
            settings.Watchdog.HeartbeatIntervalSeconds <= 0 || settings.Watchdog.ProgressTimeoutSeconds <= 0)
        {
            throw new InvalidDataException("monitor_settings_invalid");
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string? Resolve(string? value) => settings.FormatVersion == 2 && !string.IsNullOrWhiteSpace(value)
            ? Path.GetFullPath(value, folder) : value;
        return new LetheWakeConfig
        {
            ProjectName = settings.ProjectName,
            Language = settings.Language,
            StateDbPath = Resolve(settings.StateDbPath)!,
            Logging = settings.Logging with { LogDirectory = Resolve(settings.Logging.LogDirectory) },
            Alerts = settings.Alerts,
            Watchdog = settings.Watchdog with
            {
                HeartbeatFilePath = Resolve(settings.Watchdog.HeartbeatFilePath),
                WatchdogStateFilePath = Resolve(settings.Watchdog.WatchdogStateFilePath)
            }
        };
    }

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

        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine(Messages.Format(lang, "cli.config_not_found", Path.GetFullPath(configPath)));
            return 2;
        }

        LetheWakeConfig config;
        try
        {
            config = await ReadMonitorSettingsAsync(configPath, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Messages.Format(lang, "cli.fatal_error", ex.Message));
            return 2;
        }

        lang = Messages.Resolve(cliLang, config.Language);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var logger = new RollingFileLogger(config.Logging, baseFileName: "lethewake-watchdog");
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var notifier = new WebhookAlertNotifier(httpClient);

        try
        {
            return command switch
            {
                "check" => await RunCheckOnceAsync(lang, config, notifier, httpClient, logger, cts.Token),
                "daemon" => await RunDaemonAsync(lang, configPath, config, notifier, httpClient, logger, GetIntOption(args, "--interval-seconds", 60), cts.Token),
                "notify-crash" => await RunNotifyCrashAsync(
                    lang,
                    config,
                    notifier,
                    logger,
                    GetOption(args, "--unit") ?? "lethewake.service",
                    GetOption(args, "--reason") ?? "service_failed",
                    GetIntOption(args, "--log-tail-lines", 30),
                    cts.Token),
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
            logger.Error("Unhandled exception in lethewake-watchdog.", ex);
            Console.Error.WriteLine(Messages.Format(lang, "cli.fatal_error", ex.Message));
            return 1;
        }
    }

    private static async Task<int> RunCheckOnceAsync(
        AppLanguage lang,
        LetheWakeConfig config,
        IAlertNotifier notifier,
        HttpClient httpClient,
        RollingFileLogger logger,
        CancellationToken ct)
    {
        var heartbeatPath = HeartbeatFileStore.ResolveHeartbeatPath(config);
        var statePath = HeartbeatFileStore.ResolveWatchdogStatePath(config);

        var heartbeatStore = new HeartbeatFileStore(heartbeatPath, logger);
        var heartbeat = await heartbeatStore.TryReadAsync(ct);
        var previousState = await HeartbeatFileStore.ReadMonitorStateAsync(statePath, ct, logger);

        var nowUtc = DateTimeOffset.UtcNow;
        var evaluation = WatchdogEvaluator.Evaluate(heartbeat, config.Watchdog, previousState, nowUtc, language: lang);
        var stateToPersist = evaluation.NextState;

        if (evaluation.Status == WatchdogHealthStatus.Healthy)
        {
            if (evaluation.IsRecovery)
            {
                var recoveredMsg = Messages.Format(lang, "watchdog.recovered", evaluation.Detail);
                Console.WriteLine(recoveredMsg);
                logger.Info(recoveredMsg);

                if (evaluation.ShouldSendAlert)
                {
                    await TrySendAlertAsync(
                        config,
                        notifier,
                        logger,
                        new AlertNotification(
                            Severity: "INFO",
                            Code: "watchdog_recovered",
                            Title: Messages.Format(lang, "alert.watchdog_recovered.title", config.ProjectName),
                            Body: Messages.Format(lang, "alert.watchdog_recovered.body", evaluation.Detail),
                            OccurredAtUtc: nowUtc),
                        ct);
                }
            }
            else
            {
                var okMsg = Messages.Format(lang, "watchdog.ok", evaluation.Detail);
                Console.WriteLine(okMsg);
            }

            if (evaluation.ShouldPingDeadMansSwitch)
            {
                await TryPingDeadMansSwitchAsync(config, httpClient, logger, ct);
            }

            await HeartbeatFileStore.WriteMonitorStateAsync(statePath, stateToPersist, ct, logger);
            return 0;
        }

        var alertDelivered = false;
        if (evaluation.ShouldSendAlert)
        {
            var firstDetectedText = stateToPersist.FirstDetectedUtc?.ToString("O") ?? nowUtc.ToString("O");
            var notification = new AlertNotification(
                Severity: "CRITICAL",
                Code: evaluation.Code,
                Title: Messages.Format(lang, "alert.watchdog_unhealthy.title", config.ProjectName, stateToPersist.AlertCount),
                Body: Messages.Format(lang, "alert.watchdog_unhealthy.body", evaluation.Status, evaluation.Detail, firstDetectedText),
                OccurredAtUtc: nowUtc);

            alertDelivered = await TrySendAlertAsync(config, notifier, logger, notification, ct);
            if (!alertDelivered)
            {
                // Preserve previous LastAlertSentUtc so the next tick retries delivery without waiting a full repeat window.
                stateToPersist = stateToPersist with
                {
                    LastAlertSentUtc = previousState.LastAlertSentUtc,
                    AlertCount = previousState.AlertCount
                };
            }
        }

        var alertLine = Messages.Format(
            lang,
            "watchdog.unhealthy",
            evaluation.Status,
            stateToPersist.AlertCount,
            alertDelivered,
            evaluation.Detail);
        Console.Error.WriteLine(alertLine);
        logger.Error(alertLine);

        await HeartbeatFileStore.WriteMonitorStateAsync(statePath, stateToPersist, ct, logger);
        return 1;
    }

    private static async Task<int> RunDaemonAsync(
        AppLanguage lang,
        string configPath,
        LetheWakeConfig config,
        IAlertNotifier notifier,
        HttpClient httpClient,
        RollingFileLogger logger,
        int intervalSeconds,
        CancellationToken ct)
    {
        var effectiveInterval = Math.Max(10, intervalSeconds);
        var heartbeatPath = HeartbeatFileStore.ResolveHeartbeatPath(config);
        var startMsg = Messages.Format(
            lang,
            "watchdog.daemon_started",
            effectiveInterval,
            config.Watchdog.RepeatAlertIntervalSeconds,
            heartbeatPath);
        Console.WriteLine(startMsg);
        logger.Info(startMsg);

        var active = new HostConfiguration(config);
        while (!ct.IsCancellationRequested)
        {
            // The watchdog stays independent of all database adapters, even on configuration reload.
            try
            {
                var candidate = new HostConfiguration(await ReadMonitorSettingsAsync(configPath, ct));
                if (!active.RequiresRestart(candidate))
                {
                    active = candidate;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Error("watchdog_configuration_rejected", ex);
            }

            await RunCheckOnceAsync(lang, active.Config, notifier, httpClient, logger, ct);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(effectiveInterval), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        var stopMsg = Messages.Get(lang, "watchdog.daemon_stopped");
        Console.WriteLine(stopMsg);
        logger.Info(stopMsg);
        return 0;
    }

    private static async Task<int> RunNotifyCrashAsync(
        AppLanguage lang,
        LetheWakeConfig config,
        IAlertNotifier notifier,
        RollingFileLogger logger,
        string unitName,
        string reason,
        int tailLines,
        CancellationToken ct)
    {
        var excerpt = string.Empty;
        if (Console.IsInputRedirected)
        {
            excerpt = (await Console.In.ReadToEndAsync(ct)).Trim();
        }

        if (string.IsNullOrWhiteSpace(excerpt))
        {
            excerpt = RollingFileLogger.ReadTailLines(config.Logging.LogDirectory, Math.Clamp(tailLines, 5, 200));
        }

        if (excerpt.Length > 2400)
        {
            excerpt = excerpt[^2400..];
        }

        if (string.IsNullOrWhiteSpace(excerpt))
        {
            excerpt = "(no recent log excerpt available)";
        }

        var notification = new AlertNotification(
            Severity: "CRITICAL",
            Code: "watchdog_process_crashed",
            Title: Messages.Format(lang, "alert.watchdog_crash.title", config.ProjectName),
            Body: Messages.Format(lang, "alert.watchdog_crash.body", unitName, reason, excerpt),
            OccurredAtUtc: DateTimeOffset.UtcNow);

        var delivered = await TrySendAlertAsync(config, notifier, logger, notification, ct);
        var msg = Messages.Format(lang, "watchdog.crash_sent", unitName);
        logger.Error($"{msg} reason={reason}, delivered={delivered}");
        Console.WriteLine(msg);
        return delivered || config.Alerts.Channel == AlertChannelKind.None ? 0 : 1;
    }

    private static async Task<bool> TrySendAlertAsync(
        LetheWakeConfig config,
        IAlertNotifier notifier,
        RollingFileLogger logger,
        AlertNotification notification,
        CancellationToken ct)
    {
        if (config.Alerts.Channel == AlertChannelKind.None)
        {
            return false;
        }

        try
        {
            await notifier.SendAsync(config.Alerts, notification, ct);
            return true;
        }
        catch (Exception ex)
        {
            logger.Error($"Watchdog webhook delivery failed (code={notification.Code}).", ex);
            return false;
        }
    }

    private static async Task TryPingDeadMansSwitchAsync(
        LetheWakeConfig config,
        HttpClient httpClient,
        RollingFileLogger logger,
        CancellationToken ct)
    {
        var url = CredentialResolver.ResolveDeadMansSwitchUrl(config.Watchdog);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            using var response = await httpClient.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            logger.Error("Dead-man's switch heartbeat ping failed.", ex);
        }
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

    private static int UnknownCommand(AppLanguage lang, string command)
    {
        Console.Error.WriteLine(Messages.Format(lang, "cli.unknown_command", command));
        PrintUsage(lang);
        return 2;
    }

    private static void PrintUsage(AppLanguage lang)
    {
        Console.WriteLine(Messages.Get(lang, "watchdog.banner"));
        Console.WriteLine();
        Console.WriteLine(Messages.Get(lang, "watchdog.usage"));
    }
}
