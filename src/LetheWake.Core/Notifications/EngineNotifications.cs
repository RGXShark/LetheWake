using LetheWake.Contracts;
using LetheWake.Core.Localization;

namespace LetheWake.Core;

public sealed partial class SyncEngineService
{
    private async Task TryNotifySyncFailureAsync(LetheWakeConfig config, SyncRunReport report, CancellationToken ct)
    {
        if (_alertNotifier is null || !config.Alerts.NotifyOnSyncFailure || config.Alerts.Channel == AlertChannelKind.None)
        {
            return;
        }

        try
        {
            var lang = Messages.Resolve(null, config.Language);
            var modeLabel = Messages.Get(lang, $"sync.mode.{report.Mode}");
            var notification = new AlertNotification(
                Severity: "ERROR",
                Code: "sync_failed",
                Title: Messages.Format(lang, "alert.sync_failed.title", report.TableName),
                Body: Messages.Format(lang, "alert.sync_failed.body", modeLabel, report.ErrorMessage ?? "unknown"),
                OccurredAtUtc: report.FinishedAtUtc);
            await _alertNotifier.SendAsync(config.Alerts, notification, ct);
        }
        catch (Exception notifyEx)
        {
            // Never mask the original sync failure, but always record webhook delivery failure to diagnostic log.
            _diagnosticLog?.Error($"Alert webhook delivery failed for sync failure on table '{report.TableName}'.", notifyEx);
        }
    }

    private async Task TryNotifyInspectionFailureAsync(LetheWakeConfig config, InspectionReport report, CancellationToken ct)
    {
        if (_alertNotifier is null || !config.Alerts.NotifyOnInspectionMismatch || config.Alerts.Channel == AlertChannelKind.None)
        {
            return;
        }

        try
        {
            var lang = Messages.Resolve(null, config.Language);
            var notification = new AlertNotification(
                Severity: "ERROR",
                Code: "inspection_failed",
                Title: Messages.Format(lang, "alert.inspect_failed.title", report.TableName),
                Body: Messages.Format(lang, "alert.inspect_failed.body", report.ErrorMessage ?? "unknown"),
                OccurredAtUtc: report.CheckedAtUtc);
            await _alertNotifier.SendAsync(config.Alerts, notification, ct);
        }
        catch (Exception notifyEx)
        {
            _diagnosticLog?.Error($"Alert webhook delivery failed for inspection failure on table '{report.TableName}'.", notifyEx);
        }
    }

    private async Task TryNotifyInspectionMismatchAsync(LetheWakeConfig config, InspectionReport report, CancellationToken ct)
    {
        if (_alertNotifier is null || !config.Alerts.NotifyOnInspectionMismatch || config.Alerts.Channel == AlertChannelKind.None)
        {
            return;
        }

        try
        {
            var lang = Messages.Resolve(null, config.Language);
            var notification = new AlertNotification(
                Severity: report.HealedPartitions.Count == report.Mismatches.Count ? "WARN" : "ERROR",
                Code: "inspection_mismatch",
                Title: Messages.Format(lang, "alert.inspect_mismatch.title", report.TableName),
                Body: Messages.Format(
                    lang,
                    "alert.inspect_mismatch.body",
                    report.FromDay.ToString("yyyy-MM-dd"),
                    report.ToDay.ToString("yyyy-MM-dd"),
                    report.Mismatches.Count,
                    report.HealedPartitions.Count),
                OccurredAtUtc: report.CheckedAtUtc);
            await _alertNotifier.SendAsync(config.Alerts, notification, ct);
        }
        catch (Exception notifyEx)
        {
            _diagnosticLog?.Error($"Alert webhook delivery failed for inspection mismatch on table '{report.TableName}'.", notifyEx);
        }
    }

}
