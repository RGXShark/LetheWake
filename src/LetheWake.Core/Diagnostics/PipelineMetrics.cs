using System.Diagnostics;
using System.Diagnostics.Metrics;
using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>Low-cardinality, opt-in BCL measurements. Never tag a metric with a physical object,
/// credential, row, batch label or user-provided pipeline name.</summary>
internal static class PipelineMetrics
{
    private static readonly Meter s_meter = new("LetheWake.Pipelines", "1.0");
    private static readonly Histogram<double> s_latency = s_meter.CreateHistogram<double>("lethewake.batch.duration", "ms");
    private static readonly Counter<long> s_errors = s_meter.CreateCounter<long>("lethewake.run.errors");
    private static readonly Counter<long> s_skips = s_meter.CreateCounter<long>("lethewake.transform.skipped", "rows");
    private static readonly Histogram<int> s_open = s_meter.CreateHistogram<int>("lethewake.recovery.open", "batches");
    private static readonly Histogram<double> s_age = s_meter.CreateHistogram<double>("lethewake.pending.oldest", "s");
    private static readonly UpDownCounter<long> s_budget = s_meter.CreateUpDownCounter<long>("lethewake.buffers.reserved", "By");
    private static readonly Counter<long> s_diagnosticsRecorded = s_meter.CreateCounter<long>("lethewake.diagnostics.recorded");
    private static readonly Counter<long> s_diagnosticsDropped = s_meter.CreateCounter<long>("lethewake.diagnostics.dropped");
    private static readonly Histogram<double> s_runStageDuration =
        s_meter.CreateHistogram<double>("lethewake.run.stage.duration", "ms",
            "Observed duration of a transfer stage. The only tag is the low-cardinality stage token.");
    private static readonly Counter<long> s_runsCompleted =
        s_meter.CreateCounter<long>("lethewake.run.completed", "runs",
            "Completed diagnostic runs. Tags are limited to the low-cardinality mode and outcome tokens.");

    internal static void Reserve(long delta) => s_budget.Add(delta);

    private static readonly Histogram<double> s_enqueue = s_meter.CreateHistogram<double>("lethewake.channel.enqueue", "ms");
    private static readonly Histogram<int> s_depth = s_meter.CreateHistogram<int>("lethewake.channel.depth", "batches");
    private static readonly Counter<long> s_encoded = s_meter.CreateCounter<long>("lethewake.batch.encoded", "By");

    internal static void Encoded(int bytes)
    {
        if (s_encoded.Enabled) s_encoded.Add(bytes);
    }

    internal static long BeginEnqueue() => s_enqueue.Enabled || s_depth.Enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void EndEnqueue(long start, int? depth)
    {
        if (start == 0) return;
        s_enqueue.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (depth.HasValue) s_depth.Record(depth.Value);
    }

    /// <summary>Counts diagnostic events accepted by a bounded buffer (no labels or other high-cardinality tags).</summary>
    internal static void DiagnosticRecorded() => s_diagnosticsRecorded.Add(1);

    /// <summary>Counts diagnostic events evicted from a bounded buffer (no labels or other high-cardinality tags).</summary>
    internal static void DiagnosticDropped() => s_diagnosticsDropped.Add(1);

    /// <summary>
    /// Records one real stage duration. The single tag is the fixed stage enum token; project, table,
    /// pipeline, label, transaction and exception text are never allowed as metric dimensions.
    /// </summary>
    internal static void RunStage(RunStageKind stage, double durationMs)
    {
        if (!Enum.IsDefined(stage) || !double.IsFinite(durationMs) || durationMs < 0)
        {
            return;
        }

        s_runStageDuration.Record(durationMs, new KeyValuePair<string, object?>("stage", StageTag(stage)));
    }

    /// <summary>Counts a completed run with low-cardinality mode/outcome tags only.</summary>
    internal static void RunCompleted(bool succeeded, SyncMode? mode)
    {
        var tags = new TagList
        {
            { "mode", mode?.ToString().ToLowerInvariant() ?? "unknown" },
            { "outcome", succeeded ? "succeeded" : "failed" }
        };
        s_runsCompleted.Add(1, tags);
    }

    private static string StageTag(RunStageKind stage) => stage switch
    {
        RunStageKind.Read => "read",
        RunStageKind.Encode => "encode",
        RunStageKind.Compress => "compress",
        RunStageKind.Upload => "upload",
        RunStageKind.Confirm => "confirm",
        RunStageKind.QueryState => "query_state",
        RunStageKind.Persist => "persist",
        _ => "unknown"
    };

    internal static void Batch(string provider, long started) =>
        s_latency.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("sink", provider));

    internal static void Observe(string source, string sink, SyncRunReport report)
    {
        var tags = new TagList { { "source", source }, { "sink", sink }, { "mode", report.Mode.ToString() } };
        if (!report.Succeeded) s_errors.Add(1, tags);
        if (report.RowsSkippedByTransform != 0) s_skips.Add(report.RowsSkippedByTransform, tags);
    }

    internal static void Recovery(string sink, int open, IReadOnlyList<PendingOperation> pending)
    {
        var tag = new KeyValuePair<string, object?>("sink", sink);
        s_open.Record(open, tag);
        if (pending.Count == 0) return;
        var oldest = pending.Min(p => p.SubmittedAt ?? p.Watermark?.UpdatedAtUtc);
        if (oldest.HasValue) s_age.Record(Math.Max(0, (DateTimeOffset.UtcNow - oldest.Value).TotalSeconds), tag);
    }
}
