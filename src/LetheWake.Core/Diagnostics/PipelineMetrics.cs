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

    internal static void Reserve(long delta) => s_budget.Add(delta);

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
