using System.Diagnostics;
using LetheWake.Contracts;
using LetheWake.Core.Localization;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Pure, stateless evaluation logic for the out-of-process watchdog.
/// Detects crashed/exited/hung daemons, drives continuous repeat-alerting until recovery, and gates dead-man's switch pings.
/// </summary>
public static class WatchdogEvaluator
{
    public static WatchdogEvaluation Evaluate(
        DaemonHeartbeat? heartbeat,
        WatchdogConfig config,
        WatchdogMonitorState previousState,
        DateTimeOffset nowUtc,
        Func<int, bool>? isProcessAlive = null,
        AppLanguage language = AppLanguage.EnUs)
    {
        var processProbe = isProcessAlive ?? DefaultIsProcessAlive;
        var staleSeconds = Math.Max(30, config.StaleThresholdSeconds);
        var repeatSeconds = Math.Max(30, config.RepeatAlertIntervalSeconds);

        var (status, code, detail) = AssessHealth(heartbeat, config, nowUtc, staleSeconds, processProbe, language);

        if (status == WatchdogHealthStatus.Healthy)
        {
            var recovered = previousState.ActiveIncident;
            var nextState = new WatchdogMonitorState(
                ActiveIncident: false,
                LastIncidentCode: null,
                FirstDetectedUtc: null,
                LastAlertSentUtc: null,
                AlertCount: 0);

            return new WatchdogEvaluation(
                Status: WatchdogHealthStatus.Healthy,
                Code: "watchdog_healthy",
                Detail: detail,
                ShouldSendAlert: recovered && config.NotifyOnRecovery,
                IsRecovery: recovered,
                ShouldPingDeadMansSwitch: true,
                NextState: nextState);
        }

        var firstDetected = previousState.ActiveIncident && previousState.FirstDetectedUtc.HasValue
            ? previousState.FirstDetectedUtc.Value
            : nowUtc;

        var isNewIncident = !previousState.ActiveIncident
            || !string.Equals(previousState.LastIncidentCode, code, StringComparison.Ordinal);

        var repeatDue = previousState.LastAlertSentUtc is null
            || (nowUtc - previousState.LastAlertSentUtc.Value).TotalSeconds >= repeatSeconds;

        var shouldAlert = isNewIncident || repeatDue;
        var nextAlertCount = shouldAlert ? previousState.AlertCount + 1 : previousState.AlertCount;
        var nextLastSent = shouldAlert ? nowUtc : previousState.LastAlertSentUtc;

        var updatedState = new WatchdogMonitorState(
            ActiveIncident: true,
            LastIncidentCode: code,
            FirstDetectedUtc: firstDetected,
            LastAlertSentUtc: nextLastSent,
            AlertCount: nextAlertCount);

        return new WatchdogEvaluation(
            Status: status,
            Code: code,
            Detail: detail,
            ShouldSendAlert: shouldAlert,
            IsRecovery: false,
            ShouldPingDeadMansSwitch: false,
            NextState: updatedState);
    }

    private static (WatchdogHealthStatus Status, string Code, string Detail) AssessHealth(
        DaemonHeartbeat? heartbeat,
        WatchdogConfig config,
        DateTimeOffset nowUtc,
        int staleSeconds,
        Func<int, bool> isProcessAlive,
        AppLanguage language)
    {
        if (heartbeat is null)
        {
            return (
                WatchdogHealthStatus.MissingHeartbeat,
                "watchdog_missing_heartbeat",
                "Heartbeat file does not exist or cannot be parsed. Main sync daemon may not be running.");
        }

        if (string.Equals(heartbeat.State, "Crashed", StringComparison.OrdinalIgnoreCase))
        {
            return (
                WatchdogHealthStatus.DaemonCrashed,
                "watchdog_daemon_crashed",
                $"Main daemon (PID={heartbeat.ProcessId}) recorded state=Crashed at {heartbeat.LastBeatUtc:O}. LastError={heartbeat.LastError ?? "unknown"}");
        }

        if (string.Equals(heartbeat.State, "Stopped", StringComparison.OrdinalIgnoreCase))
        {
            return (
                WatchdogHealthStatus.ProcessExited,
                "watchdog_daemon_stopped",
                $"Main daemon (PID={heartbeat.ProcessId}) is stopped since {heartbeat.LastBeatUtc:O}.");
        }

        var sameHost = string.IsNullOrWhiteSpace(heartbeat.MachineName)
            || string.Equals(heartbeat.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

        if (config.CheckProcessAlive && sameHost && heartbeat.ProcessId > 0 && !isProcessAlive(heartbeat.ProcessId))
        {
            return (
                WatchdogHealthStatus.ProcessExited,
                "watchdog_process_dead",
                $"Main daemon PID={heartbeat.ProcessId} on '{heartbeat.MachineName}' is no longer alive (possible SIGKILL/OOM crash). LastBeat={heartbeat.LastBeatUtc:O}.");
        }

        var ageSeconds = (nowUtc - heartbeat.LastBeatUtc).TotalSeconds;
        var effectiveThreshold = Math.Max(staleSeconds, Math.Max(30, heartbeat.IntervalSeconds * 3));
        if (ageSeconds > effectiveThreshold)
        {
            return (
                WatchdogHealthStatus.HeartbeatStale,
                "watchdog_heartbeat_stale",
                $"Main daemon PID={heartbeat.ProcessId} heartbeat is stale ({ageSeconds:F0}s > {effectiveThreshold}s). Process may be hung or deadlocked.");
        }

        if (heartbeat.ActiveTable is { } table && heartbeat.LastProgressUtc is { } lastProgress &&
            (nowUtc - lastProgress).TotalSeconds > Math.Max(1, config.ProgressTimeoutSeconds))
        {
            return (
                WatchdogHealthStatus.TaskStalled,
                "watchdog_task_stalled",
                Messages.Format(language, "host.stalled", table, heartbeat.ActiveStage ?? "—",
                    (long)(nowUtc - lastProgress).TotalSeconds));
        }

        if (heartbeat.ConfigReloadError is not null)
        {
            return (
                WatchdogHealthStatus.ConfigurationRejected,
                "watchdog_configuration_rejected",
                Messages.Format(language, "host.rejected", heartbeat.ConfigVersion ?? "—"));
        }

        if (heartbeat.RestartRequired)
        {
            return (
                WatchdogHealthStatus.RestartRequired,
                "watchdog_restart_required",
                Messages.Format(language, "host.restart", heartbeat.ConfigVersion ?? "—",
                    heartbeat.RequestedConfigVersion ?? "—"));
        }

        if (heartbeat.ConsecutiveFailures > 0)
        {
            return (
                WatchdogHealthStatus.ConsecutiveFailures,
                "watchdog_consecutive_failures",
                $"Main daemon PID={heartbeat.ProcessId} is alive but failing continuously (consecutiveFailures={heartbeat.ConsecutiveFailures}). LastError={heartbeat.LastError ?? "unknown"}");
        }

        return (
            WatchdogHealthStatus.Healthy,
            "watchdog_healthy",
            $"PID={heartbeat.ProcessId}, cycles={heartbeat.CycleCount}, lastBeat={heartbeat.LastBeatUtc:O}");
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch
        {
            // E.g. permission denied probing another user's PID: fall back to heartbeat staleness check.
            return true;
        }
    }
}
