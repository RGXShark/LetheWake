using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// The daemon runs one table at a time. Reader and writer callbacks may be concurrent.
/// Writing a heartbeat must never count as forward progress on the active table.
/// </summary>
public sealed class DaemonProgress : IProgressSink
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, DaemonTableProgress> _tables = new(StringComparer.OrdinalIgnoreCase);
    private DaemonHeartbeat _heartbeat;
    private bool _inspection;

    public DaemonProgress(HostConfiguration config, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        var startedAt = _clock.GetUtcNow();
        _heartbeat = new DaemonHeartbeat(config.Config.ProjectName, Environment.ProcessId,
            Environment.MachineName, startedAt, startedAt, "Running", 0, 0, null,
            Interval(config.Config.Watchdog), ConfigVersion: config.Version, RequestedConfigVersion: config.Version);
    }

    private static int Interval(WatchdogConfig config) =>
        Math.Clamp(config.HeartbeatIntervalSeconds, 1, Math.Max(10, config.StaleThresholdSeconds / 3));

    public DaemonHeartbeat Snapshot()
    {
        lock (_gate)
        {
            return _heartbeat with { LastBeatUtc = _clock.GetUtcNow(), ProgressByTable = _tables.Values.ToArray() };
        }
    }

    public void UpdateConfiguration(DaemonConfiguration configuration)
    {
        lock (_gate)
        {
            var active = configuration.Active;
            if (_heartbeat.ConfigVersion != active.Version)
            {
                // A changed mapping must not display a prior mapping's successful position.
                _tables.Clear();
            }

            _heartbeat = _heartbeat with
            {
                CredentialsReady = Security.CredentialResolver.Ready(active.Config),
                ConfigVersion = active.Version,
                CatalogVersion = configuration.Registry?.CatalogVersion,
                RequestedConfigVersion = configuration.RequestedVersion,
                ConfigReloadError = configuration.ReloadError,
                RestartRequired = configuration.RestartRequired,
                IntervalSeconds = Interval(active.Config.Watchdog)
            };
        }
    }

    public void Begin(string table, string stage)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            _tables.TryGetValue(table, out var previous);
            _inspection = stage == "inspect";
            _tables[table] = new DaemonTableProgress(table, stage, 0, now,
                previous?.LastSuccessUtc, previous?.LastUpdateTime, previous?.LastSequence, previous?.LastError,
                previous?.LastInspectionUtc, previous?.LastInspectionError);
            _heartbeat = _heartbeat with { ActiveTable = table, ActiveStage = stage, LastProgressUtc = now, ProgressRows = 0 };
        }
    }

    public void Report(string table, string stage, long rows)
    {
        lock (_gate)
        {
            if (!string.Equals(_heartbeat.ActiveTable, table, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var current = _tables[table];
            if (stage == current.Stage && rows <= current.Rows)
            {
                return;
            }

            var now = _clock.GetUtcNow();
            _tables[table] = current with { Stage = stage, Rows = rows, LastProgressUtc = now };
            _heartbeat = _heartbeat with { ActiveStage = stage, LastProgressUtc = now, ProgressRows = rows };
        }
    }

    public void Finish(string table, string? error, SyncWatermark? position = null, bool skipped = false)
    {
        lock (_gate)
        {
            var current = _tables[table];
            var now = _clock.GetUtcNow();
            _tables[table] = current with
            {
                Stage = skipped ? "skipped" : error is null ? "completed" : "failed",
                LastProgressUtc = now,
                LastSuccessUtc = !_inspection && error is null ? now : current.LastSuccessUtc,
                LastUpdateTime = position?.LastUpdateTime ?? current.LastUpdateTime,
                LastSequence = position?.LastSequence ?? current.LastSequence,
                LastError = _inspection ? current.LastError : error,
                LastInspectionUtc = _inspection && !skipped ? now : current.LastInspectionUtc,
                LastInspectionError = _inspection && !skipped ? error : current.LastInspectionError
            };
            _heartbeat = _heartbeat with { ActiveTable = null, ActiveStage = null, LastProgressUtc = null, ProgressRows = 0 };
        }
    }

    public void CompleteCycle(string? error)
    {
        lock (_gate)
        {
            _heartbeat = _heartbeat with
            {
                CycleCount = _heartbeat.CycleCount + 1,
                ConsecutiveFailures = error is null ? 0 : _heartbeat.ConsecutiveFailures + 1,
                LastError = error
            };
        }
    }

    public async Task PublishAsync(IHeartbeatStore store, IDiagnosticLog logger, CancellationToken ct,
        string state = "Running", string? failure = null)
    {
        var snapshot = Snapshot();
        try
        {
            await store.WriteAsync(snapshot with
            {
                State = state,
                LastError = failure ?? snapshot.LastError,
                ConsecutiveFailures = snapshot.ConsecutiveFailures + (failure is null ? 0 : 1)
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.Error("heartbeat_write_failed", ex);
        }
    }

    public async Task PumpAsync(IHeartbeatStore store, IDiagnosticLog logger, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await PublishAsync(store, logger, ct);
                int seconds;
                lock (_gate)
                {
                    seconds = _heartbeat.IntervalSeconds;
                }

                await Task.Delay(TimeSpan.FromSeconds(seconds), _clock, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The owner waits for this loop before writing the final Stopped/Crashed snapshot.
        }
    }
}
