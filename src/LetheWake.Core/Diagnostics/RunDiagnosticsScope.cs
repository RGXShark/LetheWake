using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Async-flow-local W3 run diagnostics scope. The ambient value carries the collector and the stable
/// run correlation fields (RunId / ProjectName / PipelineId) into the transfer pipeline without
/// threading another argument through production call sites. Every call into a collector is
/// defensively isolated: no diagnostic failure may mask, replace or alter a business exception.
/// </summary>
public static class RunDiagnosticsScope
{
    internal sealed record Ambient(IRunDiagnosticsCollector? Collector, string RunId, string? ProjectName,
        string? PipelineId);

    private static readonly AsyncLocal<Ambient?> s_current = new();

    /// <summary>The collector of the current async flow, or null when no run scope is active.</summary>
    public static IRunDiagnosticsCollector? Collector => s_current.Value?.Collector;

    /// <summary>The stable run id of the current async flow, or null when no run scope is active.</summary>
    public static string? RunId => s_current.Value?.RunId;

    public static string? ProjectName => s_current.Value?.ProjectName;

    public static string? PipelineId => s_current.Value?.PipelineId;

    /// <summary>Creates a new opaque, data-free run id.</summary>
    public static string NewRunId() => "run-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Enters a run scope. The returned lease must be disposed (for example through <c>using</c>) at
    /// the end of the run; disposal restores the previous async-flow value and safely reports
    /// <see cref="IRunDiagnosticsCollector.CompleteRun"/> once. BeginRun exceptions are swallowed.
    /// </summary>
    public static RunDiagnosticsLease Begin(IRunDiagnosticsCollector? collector, RunDiagnosticSummary initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        var summary = string.IsNullOrWhiteSpace(initial.RunId) ? initial with { RunId = NewRunId() } : initial;
        var previous = s_current.Value;
        s_current.Value = new Ambient(collector, summary.RunId, summary.ProjectName, summary.PipelineId);
        if (collector is not null)
        {
            try
            {
                collector.BeginRun(summary);
            }
            catch (Exception)
            {
                // Diagnostics are advisory: a collector failure must never fail or change the run.
            }
        }

        return new RunDiagnosticsLease(collector, summary, previous);
    }

    /// <summary>
    /// Records one stage sample against the current ambient run. A no-op outside a run scope; every
    /// collector exception is swallowed so the business path continues unchanged.
    /// </summary>
    public static void RecordStage(RunStageSample sample)
    {
        try
        {
            if (sample is null)
            {
                return;
            }

            var current = s_current.Value;
            if (current?.Collector is { } collector)
            {
                collector.RecordStage(current.RunId, sample);
            }
        }
        catch (Exception)
        {
            // Safe by contract: a collector exception is never the run's failure.
        }
    }

    /// <summary>
    /// Records one already-redacted diagnostic event against the current ambient run and fills any
    /// missing RunId / ProjectName / PipelineId correlation from the scope. A no-op outside a run
    /// scope; every collector exception is swallowed.
    /// </summary>
    public static void RecordEvent(DiagnosticEvent diagnosticEvent)
    {
        try
        {
            if (diagnosticEvent is null)
            {
                return;
            }

            var current = s_current.Value;
            if (current?.Collector is not { } collector)
            {
                return;
            }

            var stamped = diagnosticEvent with
            {
                RunId = diagnosticEvent.RunId ?? current.RunId,
                ProjectName = diagnosticEvent.ProjectName ?? current.ProjectName,
                PipelineId = diagnosticEvent.PipelineId ?? current.PipelineId
            };
            collector.RecordEvent(current.RunId, stamped);
        }
        catch (Exception)
        {
            // Safe by contract: a collector exception is never the run's failure.
        }
    }

    /// <summary>
    /// Scope handle returned by <see cref="Begin"/>. <see cref="Complete"/> supplies the final
    /// outcome summary (success / first error / metrics) before disposal; <see cref="Dispose"/>
    /// restores the previous ambient context and reports CompleteRun with that summary. If no
    /// explicit completion was supplied, disposal reports a failed completion rather than claiming
    /// success. All collector failures are swallowed.
    /// </summary>
    public sealed class RunDiagnosticsLease : IDisposable
    {
        private readonly IRunDiagnosticsCollector? _collector;
        private readonly Ambient? _previous;
        private RunDiagnosticSummary? _completion;
        private bool _disposed;

        internal RunDiagnosticsLease(IRunDiagnosticsCollector? collector, RunDiagnosticSummary initial,
            Ambient? previous)
        {
            _collector = collector;
            Initial = initial;
            _previous = previous;
        }

        /// <summary>The summary passed to BeginRun (with a normalized non-blank RunId).</summary>
        public RunDiagnosticSummary Initial { get; }

        /// <summary>
        /// Supplies the final completion summary. The stable RunId is always the scope's RunId;
        /// omitted identity fields fall back to <see cref="Initial"/>. Does nothing after disposal.
        /// </summary>
        public void Complete(RunDiagnosticSummary completion)
        {
            ArgumentNullException.ThrowIfNull(completion);
            if (_disposed)
            {
                return;
            }

            _completion = completion with
            {
                RunId = Initial.RunId,
                ProjectName = completion.ProjectName ?? Initial.ProjectName,
                TableName = completion.TableName ?? Initial.TableName,
                PipelineId = completion.PipelineId ?? Initial.PipelineId,
                Mode = completion.Mode ?? Initial.Mode,
                StartedAtUtc = completion.StartedAtUtc == default ? Initial.StartedAtUtc : completion.StartedAtUtc
            };
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            s_current.Value = _previous;
            if (_collector is null)
            {
                return;
            }

            var summary = _completion ?? (Initial with
            {
                FinishedAtUtc = DateTimeOffset.UtcNow,
                Succeeded = false
            });
            try
            {
                _collector.CompleteRun(summary);
            }
            catch (Exception)
            {
                // Safe by contract: completion diagnostics must never mask a business exception.
            }
        }
    }
}
