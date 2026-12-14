using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using Xunit;

namespace LetheWake.Tests;

public sealed class WatchdogTests
{
    [Fact]
    public void InspectionDoesNotHideFailedSyncOrFalselyAdvanceItsSuccessTime()
    {
        var clock = new ManualClock();
        var progress = new DaemonProgress(new HostConfiguration(new LetheWakeConfig()), clock);
        progress.Begin("orders", "sync");
        progress.Finish("orders", "sync_failed");
        clock.Advance(30);
        progress.Begin("orders", "inspect");
        progress.Finish("orders", null);
        var item = Assert.Single(progress.Snapshot().ProgressByTable!);
        Assert.Equal("sync_failed", item.LastError);
        Assert.Null(item.LastSuccessUtc);
        Assert.Equal(clock.GetUtcNow(), item.LastInspectionUtc);
        Assert.Null(item.LastInspectionError);

        progress.Begin("dimension", "inspect");
        progress.Finish("dimension", null, skipped: true);
        var skipped = Assert.Single(progress.Snapshot().ProgressByTable!, t => t.TableName == "dimension");
        Assert.Equal("skipped", skipped.Stage);
        Assert.Null(skipped.LastInspectionUtc);
    }

    [Fact]
    public async Task IndependentPulse_ContinuesWhileATableIsRunning()
    {
        var config = new LetheWakeConfig { Watchdog = new WatchdogConfig { HeartbeatIntervalSeconds = 1 } };
        var monitor = new DaemonProgress(new HostConfiguration(config));
        var logger = new RollingFileLogger(new LoggingConfig());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var store = new PulseStore();
        monitor.Begin("orders", "read");
        var pump = monitor.PumpAsync(store, logger, stop.Token);
        var first = await store.Beats.Reader.ReadAsync(stop.Token);
        monitor.Report("orders", "read", 37);
        var next = await store.Beats.Reader.ReadAsync(stop.Token);
        Assert.True(next.LastBeatUtc > first.LastBeatUtc);
        Assert.Equal(37, next.ProgressRows);
        Assert.Equal(0, next.CycleCount);
        Assert.Equal("orders", next.ActiveTable);
        await stop.CancelAsync();
        await pump;
        await monitor.PublishAsync(store, logger, CancellationToken.None, "Stopped");
        Assert.Equal("Stopped", (await store.Beats.Reader.ReadAsync(CancellationToken.None)).State);
    }

    [Fact]
    public void AliveButStalledTask_IsDifferentFromAnExpiredProcessHeartbeat()
    {
        var config = new LetheWakeConfig
        {
            Watchdog = new WatchdogConfig { ProgressTimeoutSeconds = 120, StaleThresholdSeconds = 60 }
        };
        var clock = new ManualClock();
        var monitor = new DaemonProgress(new HostConfiguration(config), clock);
        var clean = new WatchdogMonitorState(false, null, null, null, 0);
        monitor.Begin("orders", "sync");
        clock.Advance(110);
        monitor.Report("orders", "write", 1);
        clock.Advance(110);
        var latest = monitor.Snapshot();
        var healthy = WatchdogEvaluator.Evaluate(latest, config.Watchdog, clean, clock.GetUtcNow(), _ => true);
        Assert.Equal(WatchdogHealthStatus.Healthy, healthy.Status);
        monitor.Report("orders", "write", 1); // Repeating a stale counter is not progress.
        clock.Advance(11);
        var stalled = WatchdogEvaluator.Evaluate(monitor.Snapshot(), config.Watchdog, clean, clock.GetUtcNow(), _ => true);
        Assert.Equal(WatchdogHealthStatus.TaskStalled, stalled.Status);
        Assert.Equal("watchdog_task_stalled", stalled.Code);
        Assert.True(stalled.ShouldSendAlert);
        Assert.False(stalled.ShouldPingDeadMansSwitch);
        clock.Advance(180);
        var stale = WatchdogEvaluator.Evaluate(latest, config.Watchdog, clean, clock.GetUtcNow(), _ => true);
        Assert.Equal(WatchdogHealthStatus.HeartbeatStale, stale.Status);

        monitor.Finish("orders", null, new SyncWatermark(null, 99, clock.GetUtcNow()));
        clock.Advance(600);
        var idle = monitor.Snapshot();
        Assert.Null(idle.ActiveTable);
        Assert.Equal(99, Assert.Single(idle.ProgressByTable!).LastSequence);
        var recovered = WatchdogEvaluator.Evaluate(idle, config.Watchdog, stalled.NextState, clock.GetUtcNow(), _ => true);
        Assert.True(recovered.IsRecovery);
    }

    [Fact]
    public void ConfigurationFailureAndRestartRequired_AreVisibleEvenWithFreshHeartbeat()
    {
        var config = new LetheWakeConfig();
        var clean = new WatchdogMonitorState(false, null, null, null, 0);
        var beat = new DaemonProgress(new HostConfiguration(config)).Snapshot();
        var bad = WatchdogEvaluator.Evaluate(beat with { ConfigReloadError = "configuration_rejected" },
            config.Watchdog, clean, beat.LastBeatUtc, _ => true);
        var restart = WatchdogEvaluator.Evaluate(beat with { RestartRequired = true },
            config.Watchdog, clean, beat.LastBeatUtc, _ => true);
        Assert.Equal(WatchdogHealthStatus.ConfigurationRejected, bad.Status);
        Assert.Equal(WatchdogHealthStatus.RestartRequired, restart.Status);
        Assert.True(bad.ShouldSendAlert);
        Assert.True(restart.ShouldSendAlert);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _time;
        public void Advance(int seconds) => _time = _time.AddSeconds(seconds);
    }

    private sealed class PulseStore : IHeartbeatStore
    {
        public System.Threading.Channels.Channel<DaemonHeartbeat> Beats { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<DaemonHeartbeat>();

        public Task WriteAsync(DaemonHeartbeat heartbeat, CancellationToken ct) =>
            Beats.Writer.WriteAsync(heartbeat, ct).AsTask();

        public Task<DaemonHeartbeat?> TryReadAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void WatchdogEvaluator_MissingHeartbeat_RepeatsAlertUntilRecovery()
    {
        var cfg = new WatchdogConfig
        {
            StaleThresholdSeconds = 120,
            RepeatAlertIntervalSeconds = 300,
            NotifyOnRecovery = true
        };

        var t0 = new DateTimeOffset(2026, 12, 11, 1, 0, 0, TimeSpan.Zero);
        var state0 = new WatchdogMonitorState(false, null, null, null, 0);

        // First check: missing heartbeat triggers alert #1 immediately.
        var eval1 = WatchdogEvaluator.Evaluate(null, cfg, state0, t0);
        Assert.Equal(WatchdogHealthStatus.MissingHeartbeat, eval1.Status);
        Assert.True(eval1.ShouldSendAlert);
        Assert.False(eval1.ShouldPingDeadMansSwitch);
        Assert.Equal(1, eval1.NextState.AlertCount);
        Assert.True(eval1.NextState.ActiveIncident);

        // Within RepeatAlertIntervalSeconds (100s < 300s): still unhealthy, throttled.
        var eval2 = WatchdogEvaluator.Evaluate(null, cfg, eval1.NextState, t0.AddSeconds(100));
        Assert.Equal(WatchdogHealthStatus.MissingHeartbeat, eval2.Status);
        Assert.False(eval2.ShouldSendAlert);
        Assert.Equal(1, eval2.NextState.AlertCount);

        // Past RepeatAlertIntervalSeconds (305s >= 300s): re-alerts continuously (#2)!
        var eval3 = WatchdogEvaluator.Evaluate(null, cfg, eval2.NextState, t0.AddSeconds(305));
        Assert.Equal(WatchdogHealthStatus.MissingHeartbeat, eval3.Status);
        Assert.True(eval3.ShouldSendAlert);
        Assert.Equal(2, eval3.NextState.AlertCount);

        // Main daemon recovers: sends recovery notification, resets state, pings dead-man's switch.
        var healthyBeat = new DaemonHeartbeat(
            ProjectName: "mes",
            ProcessId: 4242,
            MachineName: Environment.MachineName,
            StartedAtUtc: t0.AddSeconds(350),
            LastBeatUtc: t0.AddSeconds(355),
            State: "Running",
            CycleCount: 1,
            ConsecutiveFailures: 0,
            LastError: null,
            IntervalSeconds: 60);

        var eval4 = WatchdogEvaluator.Evaluate(healthyBeat, cfg, eval3.NextState, t0.AddSeconds(360), isProcessAlive: _ => true);
        Assert.Equal(WatchdogHealthStatus.Healthy, eval4.Status);
        Assert.True(eval4.IsRecovery);
        Assert.True(eval4.ShouldSendAlert);
        Assert.True(eval4.ShouldPingDeadMansSwitch);
        Assert.False(eval4.NextState.ActiveIncident);
        Assert.Equal(0, eval4.NextState.AlertCount);
    }

    [Fact]
    public void WatchdogEvaluator_DetectsDeadPid_HungProcess_AndCrashedState()
    {
        var cfg = new WatchdogConfig
        {
            StaleThresholdSeconds = 120,
            RepeatAlertIntervalSeconds = 300,
            CheckProcessAlive = true
        };
        var t0 = new DateTimeOffset(2026, 12, 11, 2, 0, 0, TimeSpan.Zero);
        var cleanState = new WatchdogMonitorState(false, null, null, null, 0);

        // 1. Process killed by SIGKILL / OOM (heartbeat still recent, but PID is gone).
        var beat = new DaemonHeartbeat("mes", 99999, Environment.MachineName, t0.AddMinutes(-10), t0.AddSeconds(-10), "Running", 5, 0, null, 60);
        var deadEval = WatchdogEvaluator.Evaluate(beat, cfg, cleanState, t0, isProcessAlive: _ => false);
        Assert.Equal(WatchdogHealthStatus.ProcessExited, deadEval.Status);
        Assert.Equal("watchdog_process_dead", deadEval.Code);
        Assert.True(deadEval.ShouldSendAlert);

        // 2. Process alive, but hung/deadlocked past threshold (400s > max(120, 60*3)).
        var staleBeat = beat with { LastBeatUtc = t0.AddSeconds(-400) };
        var staleEval = WatchdogEvaluator.Evaluate(staleBeat, cfg, cleanState, t0, isProcessAlive: _ => true);
        Assert.Equal(WatchdogHealthStatus.HeartbeatStale, staleEval.Status);
        Assert.Equal("watchdog_heartbeat_stale", staleEval.Code);
        Assert.True(staleEval.ShouldSendAlert);

        // 3. Process recorded explicit Crashed state.
        var crashBeat = beat with { State = "Crashed", LastError = "OutOfMemoryException" };
        var crashEval = WatchdogEvaluator.Evaluate(crashBeat, cfg, cleanState, t0, isProcessAlive: _ => false);
        Assert.Equal(WatchdogHealthStatus.DaemonCrashed, crashEval.Status);
        Assert.Equal("watchdog_daemon_crashed", crashEval.Code);
        Assert.True(crashEval.ShouldSendAlert);
    }

    [Fact]
    public async Task HeartbeatFileStore_AndRollingFileLogger_RoundTripAtomically()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"lethewake-wd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var beatPath = Path.Combine(tempDir, "heartbeat.json");
            var store = new HeartbeatFileStore(beatPath);
            var expected = new DaemonHeartbeat(
                "mes",
                1234,
                "linux-node-01",
                new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 11, 0, 5, 0, TimeSpan.Zero),
                "Running",
                12,
                0,
                null,
                60);

            await store.WriteAsync(expected, CancellationToken.None);
            var actual = await store.TryReadAsync(CancellationToken.None);
            Assert.Equal(expected, actual);

            var logger = new RollingFileLogger(new LoggingConfig { LogDirectory = tempDir });
            logger.Info("startup ok");
            logger.Error("sync crashed", new InvalidOperationException("boom_detail"));

            var tail = RollingFileLogger.ReadTailLines(tempDir, maxLines: 20);
            Assert.Contains("startup ok", tail, StringComparison.Ordinal);
            Assert.Contains("sync crashed", tail, StringComparison.Ordinal);
            Assert.Contains("InvalidOperationException: boom_detail", tail, StringComparison.Ordinal);
            var logged = new HeartbeatFileStore(beatPath, logger);
            await File.WriteAllTextAsync(beatPath, "{");
            Assert.Null(await logged.TryReadAsync(default));
            await HeartbeatFileStore.ReadMonitorStateAsync(beatPath, default, logger);
            Assert.Contains("monitor_read_failed", RollingFileLogger.ReadTailLines(tempDir, maxLines: 100));
            var cancelled = new CancellationToken(canceled: true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => logged.TryReadAsync(cancelled));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HeartbeatFileStore.ReadMonitorStateAsync(beatPath, cancelled));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
