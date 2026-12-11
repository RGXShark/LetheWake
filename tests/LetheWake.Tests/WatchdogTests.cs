using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using Xunit;

namespace LetheWake.Tests;

public sealed class WatchdogTests
{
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
