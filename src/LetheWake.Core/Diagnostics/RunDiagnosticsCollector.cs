using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>Bounded in-process retention facts for the diagnostics endpoints.</summary>
public sealed record RunDiagnosticsRetentionStats
{
    public int MaxRuns { get; init; }
    public int MaxEventsPerRun { get; init; }
    public int MaxStageSamplesPerStage { get; init; }
    public int RetainedRuns { get; init; }
    public int RetainedEvents { get; init; }
    public long DroppedEvents { get; init; }
    public string RetentionScope { get; init; } = RunDiagnosticsCollector.RetentionScope;
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Process-memory, strictly project-scoped run diagnostics collector for W3. It keeps the newest
/// <see cref="DefaultMaxRuns"/> runs, reuses a bounded <see cref="DiagnosticEventBuffer"/> per run and
/// keeps bounded per-stage latency samples. Nothing is persisted: <see cref="RetentionScope"/> is
/// <c>process_memory_bounded</c>. Stage percentiles are nearest-rank over the actually collected
/// samples; uncollected stages are returned as <c>Collected=false</c> with null durations, and stage
/// totals are never added together to impersonate wall-clock time.
/// </summary>
public sealed class RunDiagnosticsCollector : IRunDiagnosticsCollector
{
    public const string RetentionScope = "process_memory_bounded";
    public const string PercentileMethodology = "nearest_rank";
    public const int DefaultMaxRuns = 200;
    public const int DefaultStageSampleCapacity = 1024;

    private static readonly RunStageKind[] s_stageOrder =
    [
        RunStageKind.Read,
        RunStageKind.Encode,
        RunStageKind.Compress,
        RunStageKind.Upload,
        RunStageKind.Confirm,
        RunStageKind.QueryState,
        RunStageKind.Persist
    ];

    private readonly TimeProvider _timeProvider;
    private readonly int _maxRuns;
    private readonly int _eventCapacity;
    private readonly int _stageSampleCapacity;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RunState> _runs = new(StringComparer.Ordinal);
    private long _sequence;

    public RunDiagnosticsCollector(TimeProvider? timeProvider = null, int maxRuns = DefaultMaxRuns,
        int eventCapacity = DiagnosticEventLimits.DefaultCapacity,
        int stageSampleCapacity = DefaultStageSampleCapacity)
    {
        if (maxRuns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRuns));
        }

        if (eventCapacity < DiagnosticEventLimits.MinimumCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(eventCapacity));
        }

        if (stageSampleCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(stageSampleCapacity));
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxRuns = maxRuns;
        _eventCapacity = eventCapacity;
        _stageSampleCapacity = stageSampleCapacity;
    }

    public int MaxRuns => _maxRuns;
    public int MaxEventsPerRun => _eventCapacity;
    public int MaxStageSamplesPerStage => _stageSampleCapacity;
    public TimeProvider TimeProvider => _timeProvider;

    public void BeginRun(RunDiagnosticSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (string.IsNullOrWhiteSpace(summary.RunId))
        {
            return;
        }

        var initial = SanitizeBase(summary, fallback: null) with { RunId = summary.RunId };

        lock (_gate)
        {
            // A repeated BeginRun for the same stable RunId replaces the earlier attempt (never merges
            // a stale timeline into a new attempt).
            var state = new RunState(initial, _eventCapacity, _stageSampleCapacity, _sequence++);
            _runs[initial.RunId] = state;
            TrimToMaxRuns();
        }

        // Associate a Web background task with the run created inside its callback. AsyncLocal flow
        // reaches the collector because WebTaskManager installs the binding around the work delegate.
        var binding = RunDiagnosticsBinding.Current;
        if (binding is not null)
        {
            binding.RunId = initial.RunId;
        }
    }

    public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent)
    {
        if (diagnosticEvent is null || string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out var state))
            {
                return;
            }

            var stamped = diagnosticEvent with
            {
                // The run id is the ambient, stable association; a timeline can never be moved to
                // another run or project by an event's own correlation fields.
                RunId = runId,
                ProjectName = state.Summary.ProjectName ?? diagnosticEvent.ProjectName,
                PipelineId = state.Summary.PipelineId ?? diagnosticEvent.PipelineId
            };

            try
            {
                // The buffer sanitizes every field (whitelist summary, bounded identifiers) and pins the
                // first failure; subsequent success events can never replace it.
                state.Buffer.Record(stamped);
            }
            catch (ArgumentException)
            {
                // A malformed event (for example a missing EventId) is ignored: diagnostics are advisory.
            }
        }
    }

    public void RecordStage(string runId, RunStageSample sample)
    {
        if (sample is null || string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        if (!Enum.IsDefined(sample.Stage) || !double.IsFinite(sample.DurationMs) || sample.DurationMs < 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out var state))
            {
                return;
            }

            if (!state.StageSamples.TryGetValue(sample.Stage, out var samples))
            {
                samples = [];
                state.StageSamples[sample.Stage] = samples;
            }

            if (samples.Count >= _stageSampleCapacity)
            {
                samples.RemoveAt(0);
            }

            samples.Add(sample.DurationMs);
        }

        // Low-cardinality only: the sole tag is the stage enum token (never project/table/label).
        try
        {
            PipelineMetrics.RunStage(sample.Stage, sample.DurationMs);
        }
        catch (Exception)
        {
            // A broken metrics listener must never become a data-plane failure.
        }
    }

    public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary)
    {
        if (summary is null || string.IsNullOrWhiteSpace(summary.RunId))
        {
            return null;
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue(summary.RunId, out var state))
            {
                state = new RunState(SanitizeBase(summary, fallback: null) with { RunId = summary.RunId },
                    _eventCapacity, _stageSampleCapacity, _sequence++);
                _runs[summary.RunId] = state;
                TrimToMaxRuns();
            }

            if (summary.StageSummaries.Count > 0)
            {
                state.EngineStageSummaries = summary.StageSummaries;
            }

            var incoming = SanitizeBase(summary, state.Summary) with { RunId = state.Summary.RunId };
            var next = incoming with
            {
                // Keep the identity originating from BeginRun (never let a completion summary
                // re-home a run to another project/table/pipeline).
                ProjectName = state.Summary.ProjectName ?? incoming.ProjectName,
                TableName = state.Summary.TableName ?? incoming.TableName,
                PipelineId = state.Summary.PipelineId ?? incoming.PipelineId,
                Mode = state.Summary.Mode ?? incoming.Mode,
                StartedAtUtc = state.Summary.StartedAtUtc == default
                    ? incoming.StartedAtUtc
                    : state.Summary.StartedAtUtc
            };

            state.Summary = next;
            state.Completed = true;
            try
            {
                PipelineMetrics.RunCompleted(next.Succeeded, next.Mode);
            }
            catch (Exception)
            {
                // Metrics are advisory; the bounded summary below must still complete.
            }

            var snapshot = BuildSummary(state);
            state.Summary = snapshot;
            return snapshot;
        }
    }

    public RunDiagnosticSummary? GetRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return null;
        }

        lock (_gate)
        {
            return _runs.TryGetValue(runId, out var state) ? BuildSummary(state) : null;
        }
    }

    public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100)
    {
        if (limit <= 0)
        {
            return [];
        }

        lock (_gate)
        {
            var query = _runs.Values.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                query = query.Where(state =>
                    string.Equals(state.Summary.ProjectName, projectName, StringComparison.Ordinal));
            }

            return query
                .OrderByDescending(state => state.Summary.StartedAtUtc)
                .ThenByDescending(state => state.Sequence)
                .Take(limit)
                .Select(BuildSummary)
                .ToArray();
        }
    }

    public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null) =>
        Aggregate(projectName, fromUtc, toUtc, tableName: null);

    /// <summary>Same aggregate as the interface method with an additional exact table-name filter.</summary>
    public RunMetricsSnapshot GetMetricsSnapshotForTable(string? projectName, DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc, string? tableName) =>
        Aggregate(projectName, fromUtc, toUtc, tableName);

    /// <summary>Bounded-memory facts for the metrics endpoint (the interface snapshot has no buffer fields).</summary>
    public RunDiagnosticsRetentionStats GetRetentionStats(string? projectName = null)
    {
        lock (_gate)
        {
            var query = _runs.Values.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                query = query.Where(state =>
                    string.Equals(state.Summary.ProjectName, projectName, StringComparison.Ordinal));
            }

            var states = query.ToArray();
            return new RunDiagnosticsRetentionStats
            {
                MaxRuns = _maxRuns,
                MaxEventsPerRun = _eventCapacity,
                MaxStageSamplesPerStage = _stageSampleCapacity,
                RetainedRuns = states.Length,
                RetainedEvents = states.Sum(state => state.Buffer.Count),
                DroppedEvents = states.Sum(state => state.Buffer.Dropped)
            };
        }
    }

    private RunMetricsSnapshot Aggregate(string? projectName, DateTimeOffset? fromUtc, DateTimeOffset? toUtc,
        string? tableName)
    {
        var capturedAt = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            var stateQuery = _runs.Values.Where(state => state.Completed);
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                stateQuery = stateQuery.Where(state =>
                    string.Equals(state.Summary.ProjectName, projectName, StringComparison.Ordinal));
            }

            if (!string.IsNullOrWhiteSpace(tableName))
            {
                stateQuery = stateQuery.Where(state =>
                    string.Equals(state.Summary.TableName, tableName, StringComparison.OrdinalIgnoreCase));
            }

            if (fromUtc is not null)
            {
                stateQuery = stateQuery.Where(state => state.Summary.StartedAtUtc >= fromUtc.Value);
            }

            if (toUtc is not null)
            {
                stateQuery = stateQuery.Where(state => state.Summary.StartedAtUtc <= toUtc.Value);
            }

            var states = stateQuery.ToArray();
            var summaries = states.Select(BuildSummary).ToArray();
            return new RunMetricsSnapshot
            {
                ProjectName = projectName,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                CapturedAtUtc = capturedAt,
                TotalRuns = summaries.Length,
                SucceededRuns = summaries.Count(summary => summary.Succeeded),
                FailedRuns = summaries.Count(summary => !summary.Succeeded),
                BatchesAttempted = summaries.Sum(summary => summary.BatchesAttempted),
                BatchesVerified = summaries.Sum(summary => summary.BatchesVerified),
                Retries = summaries.Sum(summary => summary.Retries),
                RawBytes = summaries.Sum(summary => summary.RawBytes),
                CompressedBytes = summaries.Sum(summary => summary.CompressedBytes),
                RowsRead = summaries.Sum(summary => summary.RowsRead),
                RowsLoaded = summaries.Sum(summary => summary.RowsLoaded),
                StageSummaries = BuildAggregateStages(states),
                RetentionScope = RetentionScope,
                FormatVersion = 1
            };
        }
    }

    private static IReadOnlyList<RunStageMetricSummary> BuildAggregateStages(RunState[] states)
    {
        var result = new List<RunStageMetricSummary>(s_stageOrder.Length);
        foreach (var stage in s_stageOrder)
        {
            var combined = new List<double>();
            foreach (var state in states)
            {
                if (state.StageSamples.TryGetValue(stage, out var samples))
                {
                    combined.AddRange(samples);
                }
            }

            result.Add(Summarize(stage, combined));
        }

        return result;
    }

    private RunDiagnosticSummary BuildSummary(RunState state)
    {
        PinFirstError(state);
        var stages = BuildStageSummaries(state);
        var summary = state.Summary;
        return summary with
        {
            FirstErrorCode = state.PinnedCode,
            FirstErrorCategory = state.PinnedCategory,
            FirstErrorSummary = state.PinnedSummary,
            FirstErrorAtUtc = state.PinnedAt,
            StageSummaries = stages,
            Events = state.Buffer.Snapshot(),
            DroppedEvents = checked((int)Math.Min(state.Buffer.Dropped, int.MaxValue)),
            RetentionScope = RetentionScope
        };
    }

    private static void PinFirstError(RunState state)
    {
        var baseline = state.Summary;
        if (!state.HasPinned)
        {
            var firstEvent = state.Buffer.FirstError;
            if (firstEvent is not null)
            {
                state.PinnedCode = DiagnosticEventRedactor.RedactText(firstEvent.ErrorCode,
                    DiagnosticEventLimits.MaxErrorCodeLength);
                state.PinnedCategory = firstEvent.ErrorCategory == DiagnosticErrorCategory.None
                    ? null
                    : firstEvent.ErrorCategory;
                state.PinnedSummary = DiagnosticEventRedactor.RedactText(firstEvent.Summary,
                    DiagnosticEventLimits.MaxSummaryLength);
                state.PinnedAt = firstEvent.OccurredAtUtc;
                state.HasPinned = true;
            }
            else if (!string.IsNullOrWhiteSpace(baseline.FirstErrorCode) ||
                     baseline.FirstErrorCategory is not null ||
                     !string.IsNullOrWhiteSpace(baseline.FirstErrorSummary) ||
                     baseline.FirstErrorAtUtc is not null)
            {
                state.PinnedCode = DiagnosticEventRedactor.RedactText(baseline.FirstErrorCode,
                    DiagnosticEventLimits.MaxErrorCodeLength);
                state.PinnedCategory = baseline.FirstErrorCategory;
                state.PinnedSummary = DiagnosticEventRedactor.RedactText(baseline.FirstErrorSummary,
                    DiagnosticEventLimits.MaxSummaryLength);
                state.PinnedAt = baseline.FirstErrorAtUtc;
                state.HasPinned = true;
            }

            if (!state.HasPinned)
            {
                return;
            }
        }

        // Fill only absent descriptive details from a completion summary of the SAME error. Existing
        // pinned values are never replaced (a later success or a different failure cannot overwrite them).
        var engineCode = DiagnosticEventRedactor.RedactText(baseline.FirstErrorCode,
            DiagnosticEventLimits.MaxErrorCodeLength);
        var compatible = engineCode is null || state.PinnedCode is null ||
                         string.Equals(engineCode, state.PinnedCode, StringComparison.Ordinal);
        if (!compatible)
        {
            return;
        }

        state.PinnedCode ??= engineCode;
        state.PinnedCategory ??= baseline.FirstErrorCategory;
        state.PinnedAt ??= baseline.FirstErrorAtUtc;
        if (state.PinnedSummary is null && !string.IsNullOrWhiteSpace(baseline.FirstErrorSummary))
        {
            state.PinnedSummary = DiagnosticEventRedactor.RedactText(baseline.FirstErrorSummary,
                DiagnosticEventLimits.MaxSummaryLength);
        }
    }

    private IReadOnlyList<RunStageMetricSummary> BuildStageSummaries(RunState state)
    {
        var engine = new Dictionary<RunStageKind, RunStageMetricSummary>();
        foreach (var item in state.EngineStageSummaries)
        {
            engine[item.Stage] = item;
        }

        var result = new List<RunStageMetricSummary>(s_stageOrder.Length);
        foreach (var stage in s_stageOrder)
        {
            var hasSamples = state.StageSamples.TryGetValue(stage, out var samples) && samples.Count > 0;
            var hasFallback = engine.TryGetValue(stage, out var fallback) && IsUsableFallback(fallback);
            if (hasSamples)
            {
                result.Add(Summarize(stage, samples));
            }
            else if (hasFallback)
            {
                // A pipeline/host may supply already collected independent stage summaries; copy them.
                result.Add(fallback);
            }
            else
            {
                // No independent samples: explicitly uncollected, never 0 and never a sum of other stages.
                result.Add(new RunStageMetricSummary
                {
                    Stage = stage,
                    Collected = false,
                    SampleCount = 0,
                    TotalDurationMs = null,
                    P50Ms = null,
                    P95Ms = null,
                    P99Ms = null
                });
            }
        }

        return result;
    }

    private static bool IsUsableFallback(RunStageMetricSummary? summary) =>
        summary is not null && summary.Collected && summary.SampleCount > 0 &&
        summary.TotalDurationMs is not null && summary.P50Ms is not null &&
        summary.P95Ms is not null && summary.P99Ms is not null &&
        double.IsFinite(summary.TotalDurationMs.Value) && double.IsFinite(summary.P50Ms.Value) &&
        double.IsFinite(summary.P95Ms.Value) && double.IsFinite(summary.P99Ms.Value);

    private static RunStageMetricSummary Summarize(RunStageKind stage, IReadOnlyList<double> samples)
    {
        if (samples.Count == 0)
        {
            return new RunStageMetricSummary
            {
                Stage = stage,
                Collected = false,
                SampleCount = 0,
                TotalDurationMs = null,
                P50Ms = null,
                P95Ms = null,
                P99Ms = null
            };
        }

        var sorted = samples.OrderBy(value => value).ToArray();
        return new RunStageMetricSummary
        {
            Stage = stage,
            Collected = true,
            SampleCount = sorted.Length,
            TotalDurationMs = samples.Sum(),
            P50Ms = NearestRank(sorted, 50),
            P95Ms = NearestRank(sorted, 95),
            P99Ms = NearestRank(sorted, 99)
        };
    }

    /// <summary>Nearest-rank percentile: rank = ceil(p/100 * N), 1-based into the ascending samples.</summary>
    public static double NearestRank(double[] sortedAscending, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedAscending);
        if (sortedAscending.Length == 0)
        {
            throw new ArgumentException("At least one sample is required.", nameof(sortedAscending));
        }

        if (!double.IsFinite(percentile) || percentile <= 0 || percentile > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile));
        }

        var rank = (int)Math.Ceiling(sortedAscending.Length * percentile / 100.0);
        rank = Math.Clamp(rank, 1, sortedAscending.Length);
        return sortedAscending[rank - 1];
    }

    private RunDiagnosticSummary SanitizeBase(RunDiagnosticSummary summary, RunDiagnosticSummary? fallback)
    {
        var started = summary.StartedAtUtc == default && fallback is not null
            ? fallback.StartedAtUtc
            : summary.StartedAtUtc;
        return summary with
        {
            RunId = string.IsNullOrWhiteSpace(summary.RunId) ? fallback?.RunId ?? string.Empty : summary.RunId,
            ProjectName = DiagnosticEventRedactor.RedactText(summary.ProjectName ?? fallback?.ProjectName,
                DiagnosticEventLimits.MaxIdentifierLength),
            TableName = DiagnosticEventRedactor.RedactText(summary.TableName ?? fallback?.TableName,
                DiagnosticEventLimits.MaxIdentifierLength),
            PipelineId = DiagnosticEventRedactor.RedactText(summary.PipelineId ?? fallback?.PipelineId,
                DiagnosticEventLimits.MaxIdentifierLength),
            Mode = summary.Mode ?? fallback?.Mode,
            StartedAtUtc = started,
            FinishedAtUtc = summary.FinishedAtUtc ?? fallback?.FinishedAtUtc,
            FirstErrorCode = DiagnosticEventRedactor.RedactText(summary.FirstErrorCode,
                DiagnosticEventLimits.MaxErrorCodeLength),
            FirstErrorSummary = DiagnosticEventRedactor.RedactText(summary.FirstErrorSummary,
                DiagnosticEventLimits.MaxSummaryLength),
            CompressionIntent = DiagnosticEventRedactor.RedactText(summary.CompressionIntent,
                DiagnosticEventLimits.MaxReasonCodeLength),
            CompressionDegradedReason = DiagnosticEventRedactor.RedactText(summary.CompressionDegradedReason,
                DiagnosticEventLimits.MaxSummaryLength),
            StageSummaries = [],
            Events = [],
            DroppedEvents = 0,
            RetentionScope = RetentionScope
        };
    }

    private void TrimToMaxRuns()
    {
        while (_runs.Count > _maxRuns)
        {
            var oldest = _runs.Values
                .OrderBy(state => state.Summary.StartedAtUtc)
                .ThenBy(state => state.Sequence)
                .First();
            _runs.Remove(oldest.Summary.RunId);
        }
    }

    private sealed class RunState
    {
        public RunState(RunDiagnosticSummary initial, int eventCapacity, int stageSampleCapacity, long sequence)
        {
            Summary = initial;
            Sequence = sequence;
            EventCapacity = eventCapacity;
            StageSampleCapacity = stageSampleCapacity;
            Buffer = new DiagnosticEventBuffer(eventCapacity);
        }

        public RunDiagnosticSummary Summary { get; set; }
        public long Sequence { get; }
        public int EventCapacity { get; }
        public int StageSampleCapacity { get; }
        public bool Completed { get; set; }
        public DiagnosticEventBuffer Buffer { get; }
        public Dictionary<RunStageKind, List<double>> StageSamples { get; } = [];
        public IReadOnlyList<RunStageMetricSummary> EngineStageSummaries { get; set; } = [];
        public bool HasPinned { get; set; }
        public string? PinnedCode { get; set; }
        public DiagnosticErrorCategory? PinnedCategory { get; set; }
        public string? PinnedSummary { get; set; }
        public DateTimeOffset? PinnedAt { get; set; }
    }
}

/// <summary>
/// Ambient link that lets a host background task (for example <c>WebTaskManager</c>) associate the
/// run created inside its callback without threading a run id through the sync engine. The collector
/// writes the stable RunId into the current binding in <see cref="RunDiagnosticsCollector.BeginRun"/>.
/// </summary>
public sealed class RunDiagnosticsBinding
{
    private static readonly AsyncLocal<RunDiagnosticsBinding?> s_current = new();

    /// <summary>The binding installed by the current async flow, if any.</summary>
    public static RunDiagnosticsBinding? Current => s_current.Value;

    /// <summary>The run id created for the bound task; null until <c>BeginRun</c> runs.</summary>
    public string? RunId { get; set; }

    /// <summary>Installs this binding for the calling async flow until the returned scope is disposed.</summary>
    public static Scope Enter(RunDiagnosticsBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var previous = s_current.Value;
        s_current.Value = binding;
        return new Scope(previous);
    }

    /// <summary>Restores the previous async-flow binding on dispose (idempotent).</summary>
    public sealed class Scope : IDisposable
    {
        private readonly RunDiagnosticsBinding? _previous;
        private int _disposed;

        internal Scope(RunDiagnosticsBinding? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            s_current.Value = _previous;
        }
    }
}
