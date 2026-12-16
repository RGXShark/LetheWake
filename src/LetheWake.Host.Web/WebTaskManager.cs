using System.Collections.Concurrent;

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
}

/// <summary>
/// Tracks user-triggered background sync/inspect/heal jobs with real per-task cancellation support.
/// </summary>
public sealed class WebTaskManager : IDisposable
{
    private readonly ConcurrentDictionary<string, TrackedTask> _tasks = new(StringComparer.Ordinal);

    public WebTaskSnapshot Start(string action, string target, Func<CancellationToken, Task<string>> work)
        => Start(action, target, async ct => new TaskSummary(await work(ct)), null, null);

    internal WebTaskSnapshot Start(string action, string target, Func<CancellationToken, Task<TaskSummary>> work,
        string? configVersion, string? catalogVersion)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var cts = new CancellationTokenSource();
        var tracked = new TrackedTask(id, action, target, DateTimeOffset.UtcNow, cts)
        {
            ConfigVersion = configVersion,
            CatalogVersion = catalogVersion
        };
        _tasks[id] = tracked;

        _ = Task.Run(async () =>
        {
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

        return tracked.ToSnapshot();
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
            .Select(t => t.ToSnapshot())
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
        private readonly Lock _gate = new();

        public TrackedTask(string taskId, string action, string target, DateTimeOffset startedAtUtc, CancellationTokenSource cts)
        {
            TaskId = taskId;
            Action = action;
            Target = target;
            StartedAtUtc = startedAtUtc;
            _cts = cts;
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

        public WebTaskSnapshot ToSnapshot()
        {
            lock (_gate)
            {
                return new WebTaskSnapshot(TaskId, Action, Target, _status, StartedAtUtc, _finishedAtUtc, _summary?.Text, _errorMessage)
                {
                    ConfigVersion = ConfigVersion,
                    CatalogVersion = CatalogVersion,
                    SummaryKey = _summary?.Key,
                    SummaryArgs = _summary?.Arguments
                };
            }
        }

        public void Dispose() => _cts.Dispose();
    }
}
