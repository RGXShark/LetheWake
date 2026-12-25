using System.Collections.Concurrent;
using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Host.Web;

internal sealed record TaskSummary(string Text, string? Key = null, string[]? Arguments = null);

public sealed record WebTaskSnapshot(
    string TaskId,
    string Action,
    string Target,
    string Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    string? Summary,
    string? ErrorMessage)
{
    public string? ConfigVersion { get; init; }
    public string? CatalogVersion { get; init; }
    // Summary remains readable by older clients. The key lets each operator use their own language.
    public string? SummaryKey { get; init; }
    public string[]? SummaryArgs { get; init; }
    // Optional W3 diagnostics correlation; all init-only and backward compatible (older clients ignore them).
    public string? RunId { get; init; }
    public string? FirstErrorCode { get; init; }
    public string? StageSummary { get; init; }
}

/// <summary>
/// Tracks user-triggered background sync/inspect/heal jobs with real per-task cancellation support.
/// </summary>
public sealed class WebTaskManager : IDisposable
{
    private readonly ConcurrentDictionary<string, TrackedTask> _tasks = new(StringComparer.Ordinal);
    private IRunDiagnosticsCollector? _runDiagnostics;

    /// <summary>Associates completed/running tasks with the in-process diagnostics collector (never persisted).</summary>
    public void AttachRunDiagnostics(IRunDiagnosticsCollector? collector)
    {
        if (collector is not null)
        {
            _runDiagnostics = collector;
        }
    }

    public WebTaskSnapshot Start(string action, string target, Func<CancellationToken, Task<string>> work)
        => Start(action, target, async ct => new TaskSummary(await work(ct)), null, null);

    internal WebTaskSnapshot Start(string action, string target, Func<CancellationToken, Task<TaskSummary>> work,
        string? configVersion, string? catalogVersion)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var cts = new CancellationTokenSource();
        var binding = new RunDiagnosticsBinding();
        var tracked = new TrackedTask(id, action, target, DateTimeOffset.UtcNow, cts, binding)
        {
            ConfigVersion = configVersion,
            CatalogVersion = catalogVersion
        };
        _tasks[id] = tracked;

        _ = Task.Run(async () =>
        {
            using var runBinding = RunDiagnosticsBinding.Enter(binding);
            try
            {
                var summary = await work(cts.Token);
                tracked.MarkCompleted(summary);
            }
            catch (OperationCanceledException)
            {
                tracked.MarkCancelled();
            }
            catch (Exception ex)
            {
                tracked.MarkFailed(ConfigDocumentStore.MaskConnectionString(ex.Message));
            }
            finally
            {
                TrimOldTasks();
            }
        });

        return tracked.ToSnapshot(_runDiagnostics);
    }

    public bool TryCancel(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var tracked) || !tracked.IsRunning)
        {
            return false;
        }

        tracked.RequestCancel();
        return true;
    }

    public IReadOnlyList<WebTaskSnapshot> ListRecent(int limit = 25) =>
        _tasks.Values
            .OrderByDescending(t => t.StartedAtUtc)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(t => t.ToSnapshot(_runDiagnostics))
            .ToList();

    private void TrimOldTasks()
    {
        if (_tasks.Count <= 60)
        {
            return;
        }

        var old = _tasks.Values
            .Where(t => !t.IsRunning)
            .OrderBy(t => t.StartedAtUtc)
            .Take(_tasks.Count - 40)
            .ToList();

        foreach (var item in old)
        {
            if (_tasks.TryRemove(item.TaskId, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    public void Dispose()
    {
        foreach (var task in _tasks.Values)
        {
            task.Dispose();
        }

        _tasks.Clear();
    }

    private sealed class TrackedTask : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly RunDiagnosticsBinding _binding;
        private readonly Lock _gate = new();

        public TrackedTask(string taskId, string action, string target, DateTimeOffset startedAtUtc,
            CancellationTokenSource cts, RunDiagnosticsBinding binding)
        {
            TaskId = taskId;
            Action = action;
            Target = target;
            StartedAtUtc = startedAtUtc;
            _cts = cts;
            _binding = binding;
        }

        public string TaskId { get; }
        public string Action { get; }
        public string Target { get; }
        public DateTimeOffset StartedAtUtc { get; }
        public string? ConfigVersion { get; init; }
        public string? CatalogVersion { get; init; }

        private string _status = "Running";
        private DateTimeOffset? _finishedAtUtc;
        private TaskSummary? _summary;
        private string? _errorMessage;

        public bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    return _status == "Running";
                }
            }
        }

        public void RequestCancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void MarkCompleted(TaskSummary summary)
        {
            lock (_gate)
            {
                _status = "Succeeded";
                _summary = summary;
                _finishedAtUtc = DateTimeOffset.UtcNow;
            }
        }

        public void MarkCancelled()
        {
            lock (_gate)
            {
                _status = "Cancelled";
                _errorMessage = "Cancelled by operator.";
                _finishedAtUtc = DateTimeOffset.UtcNow;
            }
        }

        public void MarkFailed(string error)
        {
            lock (_gate)
            {
                _status = "Failed";
                _errorMessage = error;
                _finishedAtUtc = DateTimeOffset.UtcNow;
            }
        }

        public WebTaskSnapshot ToSnapshot(IRunDiagnosticsCollector? collector)
        {
            lock (_gate)
            {
                RunDiagnosticSummary? run = null;
                var runId = _binding.RunId;
                if (runId is not null && collector is not null)
                {
                    try
                    {
                        run = collector.GetRun(runId);
                    }
                    catch (Exception)
                    {
                        // Diagnostics are advisory: a task snapshot must stay readable even if lookup fails.
                        run = null;
                    }
                }

                return new WebTaskSnapshot(TaskId, Action, Target, _status, StartedAtUtc, _finishedAtUtc, _summary?.Text, _errorMessage)
                {
                    ConfigVersion = ConfigVersion,
                    CatalogVersion = CatalogVersion,
                    SummaryKey = _summary?.Key,
                    SummaryArgs = _summary?.Arguments,
                    RunId = runId,
                    FirstErrorCode = run?.FirstErrorCode,
                    StageSummary = BuildStageSummary(run)
                };
            }
        }

        public void Dispose() => _cts.Dispose();
    }

    private static string? BuildStageSummary(RunDiagnosticSummary? run)
    {
        if (run is null)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var stage in run.StageSummaries)
        {
            if (!stage.Collected || stage.SampleCount <= 0 || stage.P50Ms is not { } p50 || !double.IsFinite(p50))
            {
                continue;
            }

            parts.Add($"{stage.Stage}={p50.ToString("0.###", CultureInfo.InvariantCulture)}ms");
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}
