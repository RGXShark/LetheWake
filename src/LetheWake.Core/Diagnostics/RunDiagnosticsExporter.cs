using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>Bounded options for a read-only diagnostics preview or export.</summary>
public sealed record RunDiagnosticsExportOptions
{
    public string? TableName { get; init; }
    public int MaxRuns { get; init; } = RunDiagnosticsExporter.DefaultMaxRuns;
    public int MaxEvents { get; init; } = RunDiagnosticsExporter.DefaultMaxEvents;
    public int MaxBytes { get; init; } = RunDiagnosticsExporter.DefaultMaxBytes;
    public int TimeoutMs { get; init; } = RunDiagnosticsExporter.DefaultTimeoutMs;
}

public enum RunDiagnosticsExportStatus
{
    Ok,
    TimedOut,
    Failed
}

/// <summary>Result of a deterministic, redacted diagnostics report build (preview and download share it).</summary>
public sealed record RunDiagnosticsExportResult
{
    public RunDiagnosticsExportStatus Status { get; init; } = RunDiagnosticsExportStatus.Failed;
    public string? ErrorCode { get; init; }
    public string Json { get; init; } = "{}";
    public byte[] Utf8Bytes { get; init; } = [];
    public int SchemaVersion { get; init; } = RunDiagnosticsExporter.SchemaVersion;
    public int IncludedRuns { get; init; }
    public int TotalMatchingRuns { get; init; }
    public int IncludedEvents { get; init; }
    public bool TruncatedRuns { get; init; }
    public bool TruncatedEvents { get; init; }
    public bool TruncatedBytes { get; init; }
    public string? FileName { get; init; }
    public bool Succeeded => Status == RunDiagnosticsExportStatus.Ok;
    public bool TimedOut => Status == RunDiagnosticsExportStatus.TimedOut;
    public bool Truncated => TruncatedRuns || TruncatedEvents || TruncatedBytes;
}

/// <summary>
/// Builds the versioned (<c>schemaVersion: 1</c>) redacted diagnostics views shared by the Web API,
/// the CLI and both export channels. Every returned tree is run through
/// <see cref="DiagnosticEventRedactor.RedactTree"/> before serialization; percentiles always carry
/// the <c>nearest_rank</c> methodology, sample count and observation window, and uncollected stages
/// stay null. Preview and download call the same <see cref="Export"/> routine with the same limits.
/// </summary>
public static class RunDiagnosticsExporter
{
    public const int SchemaVersion = 1;
    public const string Methodology = RunDiagnosticsCollector.PercentileMethodology;
    public const int DefaultMaxRuns = 50;
    public const int MaximumMaxRuns = RunDiagnosticsCollector.DefaultMaxRuns;
    public const int DefaultMaxEvents = 200;
    public const int MaximumMaxEvents = 5000;
    public const int DefaultMaxBytes = 1_048_576;
    public const int MinimumMaxBytes = 1024;
    public const int MaximumMaxBytes = 8_388_608;
    public const int DefaultTimeoutMs = 5_000;
    public const int MinimumTimeoutMs = 50;
    public const int MaximumTimeoutMs = 30_000;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    // Compact JSON is used so the maxBytes accounting is exact (no indentation-dependent growth).
    // The console formats the parsed JSON for display; the bytes served/downloaded stay identical.
    private static readonly JsonSerializerOptions s_exportJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Applies documented defaults and clamps all four bounds. Invalid/zero values use the default
    /// (HTTP handlers reject negative/zero user input before calling this).
    /// </summary>
    public static RunDiagnosticsExportOptions Normalize(RunDiagnosticsExportOptions? options)
    {
        options ??= new RunDiagnosticsExportOptions();
        return new RunDiagnosticsExportOptions
        {
            TableName = string.IsNullOrWhiteSpace(options.TableName) ? null : options.TableName.Trim(),
            MaxRuns = Math.Clamp(options.MaxRuns <= 0 ? DefaultMaxRuns : options.MaxRuns, 1, MaximumMaxRuns),
            MaxEvents = Math.Clamp(options.MaxEvents < 0 ? DefaultMaxEvents : options.MaxEvents, 0, MaximumMaxEvents),
            MaxBytes = Math.Clamp(options.MaxBytes <= 0 ? DefaultMaxBytes : options.MaxBytes, MinimumMaxBytes,
                MaximumMaxBytes),
            TimeoutMs = Math.Clamp(options.TimeoutMs <= 0 ? DefaultTimeoutMs : options.TimeoutMs, MinimumTimeoutMs,
                MaximumTimeoutMs)
        };
    }

    /// <summary>Run list for the console: summaries only (no timelines), bounded and newest first.</summary>
    public static JsonObject DescribeRuns(IRunDiagnosticsCollector? collector, string projectName, string? tableName,
        int limit, DateTimeOffset capturedAtUtc)
    {
        var all = collector?.ListRuns(projectName, int.MaxValue) ?? Array.Empty<RunDiagnosticSummary>();
        var filtered = all
            .Where(run => string.IsNullOrWhiteSpace(tableName) ||
                          string.Equals(run.TableName, tableName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(run => run.StartedAtUtc)
            .ToArray();
        var limited = limit <= 0
            ? Array.Empty<RunDiagnosticSummary>()
            : filtered.Take(limit).ToArray();

        var runs = new JsonArray();
        foreach (var run in limited)
        {
            runs.Add(DescribeRun(run, capturedAtUtc, includeEvents: false));
        }

        var node = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["generatedAtUtc"] = JsonValue.Create(capturedAtUtc),
            ["projectName"] = TextNode(projectName),
            ["tableName"] = TextNode(tableName),
            ["methodology"] = Methodology,
            ["retentionScope"] = RunDiagnosticsCollector.RetentionScope,
            ["retention"] = RetentionNode(collector, projectName),
            ["totalRuns"] = filtered.Length,
            ["windowStartUtc"] = DateNode(filtered.Length == 0
                ? (DateTimeOffset?)null
                : filtered.Min(run => run.StartedAtUtc)),
            ["windowEndUtc"] = DateNode(filtered.Length == 0
                ? (DateTimeOffset?)null
                : filtered.Max(run => run.FinishedAtUtc ?? run.StartedAtUtc)),
            ["truncated"] = filtered.Length > limited.Length,
            ["runs"] = runs
        };
        return (JsonObject)DiagnosticEventRedactor.RedactTree(node)!;
    }

    /// <summary>Detail of one run with its timeline, per-stage nearest-rank summaries and suggestions.</summary>
    public static JsonObject DescribeRun(RunDiagnosticSummary run, DateTimeOffset capturedAtUtc,
        bool includeEvents = true)
    {
        ArgumentNullException.ThrowIfNull(run);
        var node = BuildRunNode(run, includeEvents ? run.Events : [], capturedAtUtc);
        return (JsonObject)DiagnosticEventRedactor.RedactTree(node)!;
    }

    /// <summary>Project-scoped metrics with low-cardinality stage percentiles and buffer counters.</summary>
    public static JsonObject DescribeMetrics(IRunDiagnosticsCollector? collector, string projectName,
        DateTimeOffset? fromUtc, DateTimeOffset? toUtc, DateTimeOffset capturedAtUtc, string? tableName = null)
    {
        var snapshot = collector is null
            ? new RunMetricsSnapshot { CapturedAtUtc = capturedAtUtc }
            : collector is RunDiagnosticsCollector concrete
                ? concrete.GetMetricsSnapshotForTable(projectName, fromUtc, toUtc, tableName)
                : collector.GetMetricsSnapshot(projectName, fromUtc, toUtc);

        var allRuns = collector?.ListRuns(projectName, int.MaxValue) ?? Array.Empty<RunDiagnosticSummary>();
        var considered = allRuns.Where(run =>
                run.FinishedAtUtc is not null &&
                (string.IsNullOrWhiteSpace(tableName) ||
                 string.Equals(run.TableName, tableName, StringComparison.OrdinalIgnoreCase)) &&
                (fromUtc is null || run.StartedAtUtc >= fromUtc.Value) &&
                (toUtc is null || run.StartedAtUtc <= toUtc.Value))
            .ToArray();
        DateTimeOffset? windowStart = considered.Length == 0
            ? null
            : considered.Min(run => run.StartedAtUtc);
        DateTimeOffset? windowEnd = considered.Length == 0
            ? null
            : considered.Max(run => run.FinishedAtUtc ?? run.StartedAtUtc);

        var node = JsonSerializer.SerializeToNode(snapshot, s_jsonOptions)!.AsObject();
        node["methodology"] = Methodology;
        node["windowStartUtc"] = DateNode(windowStart);
        node["windowEndUtc"] = DateNode(windowEnd);
        node["retentionScope"] = snapshot.RetentionScope ?? RunDiagnosticsCollector.RetentionScope;
        node["buffers"] = RetentionNode(collector, projectName);
        if (node["stageSummaries"] is JsonArray stages)
        {
            DecorateStages(stages, windowStart, windowEnd);
        }

        return (JsonObject)DiagnosticEventRedactor.RedactTree(node)!;
    }

    /// <summary>
    /// Shared preview/download builder. It is synchronous and bounded by all four limits:
    /// <c>maxRuns</c>, total <c>maxEvents</c>, exact serialized UTF-8 <c>maxBytes</c> and wall-clock
    /// <c>timeoutMs</c>. It never throws for collector/serialization failures; a failure is returned
    /// as a status that the caller can display without touching the business outcome.
    /// </summary>
    public static RunDiagnosticsExportResult Export(IRunDiagnosticsCollector? collector, string projectName,
        RunDiagnosticsExportOptions? options = null, TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        var bounds = Normalize(options);
        var clock = timeProvider ?? TimeProvider.System;
        var startedTimestamp = Stopwatch.GetTimestamp();
        var generatedAt = clock.GetUtcNow();

        bool TimedOut() => cancellationToken.IsCancellationRequested ||
                           Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds > bounds.TimeoutMs;

        RunDiagnosticsExportResult Failure(string code, RunDiagnosticsExportStatus status,
            int matching = 0, int includedRuns = 0, int includedEvents = 0, string? fileName = null) => new()
        {
            Status = status,
            // Error codes are constants, but they still pass the redaction boundary: a failed
            // export must never reflect a raw exception message or caller-supplied payload.
            ErrorCode = DiagnosticEventRedactor.RedactText(code, DiagnosticEventLimits.MaxErrorCodeLength)
                        ?? "diagnostics_export_failed",
            TotalMatchingRuns = matching,
            IncludedRuns = includedRuns,
            IncludedEvents = includedEvents,
            FileName = fileName
        };

        try
        {
            if (TimedOut())
            {
                return Failure("diagnostics_export_timeout", RunDiagnosticsExportStatus.TimedOut);
            }

            var matching = (collector?.ListRuns(projectName, int.MaxValue) ?? Array.Empty<RunDiagnosticSummary>())
                .Where(run => string.IsNullOrWhiteSpace(bounds.TableName) ||
                              string.Equals(run.TableName, bounds.TableName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(run => run.StartedAtUtc)
                .ToArray();
            var metrics = DescribeMetrics(collector, projectName, null, null, generatedAt, bounds.TableName);
            DateTimeOffset? windowStart = matching.Length == 0
                ? null
                : matching.Min(run => run.StartedAtUtc);
            DateTimeOffset? windowEnd = matching.Length == 0
                ? null
                : matching.Max(run => run.FinishedAtUtc ?? run.StartedAtUtc);
            var fileName = BuildFileName(projectName, "project", generatedAt);

            var report = new JsonObject
            {
                ["schemaVersion"] = SchemaVersion,
                ["generatedAtUtc"] = JsonValue.Create(generatedAt),
                ["projectName"] = TextNode(projectName),
                ["tableName"] = TextNode(bounds.TableName),
                ["methodology"] = Methodology,
                ["retentionScope"] = RunDiagnosticsCollector.RetentionScope,
                ["windowStartUtc"] = DateNode(windowStart),
                ["windowEndUtc"] = DateNode(windowEnd),
                ["limits"] = new JsonObject
                {
                    ["maxRuns"] = bounds.MaxRuns,
                    ["maxEvents"] = bounds.MaxEvents,
                    ["maxBytes"] = bounds.MaxBytes,
                    ["timeoutMs"] = bounds.TimeoutMs
                },
                ["counts"] = new JsonObject
                {
                    ["matchingRuns"] = matching.Length,
                    ["includedRuns"] = 0,
                    ["matchingEvents"] = matching.Sum(run => run.Events.Count),
                    ["includedEvents"] = 0
                },
                ["truncated"] = new JsonObject
                {
                    ["runs"] = false,
                    ["events"] = false,
                    ["bytes"] = false,
                    ["any"] = false
                },
                ["metrics"] = metrics,
                ["runs"] = new JsonArray()
            };
            var runs = report["runs"]!.AsArray();

            var truncatedRuns = false;
            var truncatedEvents = false;
            var truncatedBytes = false;
            var includedRuns = 0;
            var includedEvents = 0;
            var remainingEvents = bounds.MaxEvents;

            void UpdateAccounting()
            {
                report["counts"] = new JsonObject
                {
                    ["matchingRuns"] = matching.Length,
                    ["includedRuns"] = includedRuns,
                    ["matchingEvents"] = matching.Sum(run => run.Events.Count),
                    ["includedEvents"] = includedEvents
                };
                report["truncated"] = new JsonObject
                {
                    ["runs"] = truncatedRuns,
                    ["events"] = truncatedEvents,
                    ["bytes"] = truncatedBytes,
                    ["any"] = truncatedRuns || truncatedEvents || truncatedBytes
                };
            }

            UpdateAccounting();
            var skeletonJson = report.ToJsonString(s_exportJsonOptions);
            var skeletonBytes = Encoding.UTF8.GetByteCount(skeletonJson);
            if (skeletonBytes > bounds.MaxBytes)
            {
                // A very small byte budget first drops aggregate stage detail (per-run stage summaries
                // remain when present) and then the optional aggregate metrics block. The core
                // versioned report identity and empty runs array must still fit.
                if (report["metrics"] is JsonObject metricObject && metricObject["stageSummaries"] is JsonArray)
                {
                    metricObject["stageSummaries"] = new JsonArray();
                    truncatedBytes = true;
                    skeletonJson = report.ToJsonString(s_exportJsonOptions);
                    skeletonBytes = Encoding.UTF8.GetByteCount(skeletonJson);
                }

                if (skeletonBytes > bounds.MaxBytes && report.ContainsKey("metrics"))
                {
                    report.Remove("metrics");
                    truncatedBytes = true;
                    skeletonJson = report.ToJsonString(s_exportJsonOptions);
                    skeletonBytes = Encoding.UTF8.GetByteCount(skeletonJson);
                }

                if (skeletonBytes > bounds.MaxBytes)
                {
                    return Failure("diagnostics_export_max_bytes_too_small", RunDiagnosticsExportStatus.Failed,
                        matching.Length, 0, 0, fileName);
                }
            }

            var availableBytes = bounds.MaxBytes - skeletonBytes;
            foreach (var run in matching)
            {
                if (TimedOut())
                {
                    return Failure("diagnostics_export_timeout", RunDiagnosticsExportStatus.TimedOut,
                        matching.Length, includedRuns, includedEvents, fileName);
                }

                if (includedRuns >= bounds.MaxRuns)
                {
                    truncatedRuns = true;
                    break;
                }

                var fullEventCount = run.Events.Count;
                var allowed = Math.Min(fullEventCount, remainingEvents);
                JsonObject? chosen = null;
                var chosenEventCount = 0;
                var chosenCost = 0;
                var low = 0;
                var high = allowed;
                while (low <= high)
                {
                    if (TimedOut())
                    {
                        return Failure("diagnostics_export_timeout", RunDiagnosticsExportStatus.TimedOut,
                            matching.Length, includedRuns, includedEvents, fileName);
                    }

                    var mid = low + ((high - low) / 2);
                    var candidate = ChooseRun(run, selectedEventCount: mid, generatedAt);
                    var cost = Encoding.UTF8.GetByteCount(candidate.ToJsonString(s_exportJsonOptions)) +
                               (includedRuns > 0 ? 1 : 0);
                    if (cost <= availableBytes)
                    {
                        chosen = candidate;
                        chosenEventCount = mid;
                        chosenCost = cost;
                        low = mid + 1;
                    }
                    else
                    {
                        high = mid - 1;
                    }
                }

                if (chosen is null)
                {
                    // Not even a zero-event run fits: stop adding runs and flag the byte truncation.
                    truncatedRuns = true;
                    truncatedBytes = true;
                    break;
                }

                runs.Add(chosen);
                availableBytes -= chosenCost;
                includedRuns++;
                includedEvents += chosenEventCount;
                remainingEvents -= chosenEventCount;
                if (chosenEventCount < fullEventCount)
                {
                    truncatedEvents = true;
                    if (chosenEventCount < allowed)
                    {
                        truncatedBytes = true;
                    }
                }
            }

            if (includedRuns < matching.Length)
            {
                truncatedRuns = true;
            }

            UpdateAccounting();
            var redacted = (JsonObject)DiagnosticEventRedactor.RedactTree(report)!;
            var json = redacted.ToJsonString(s_exportJsonOptions);
            var bytes = Encoding.UTF8.GetBytes(json);

            // Defensive final trim: the aggregated counts can grow by a few digits after the
            // incremental accounting was taken. Remove the oldest included events/runs until the exact
            // serialized byte length fits; never return more than maxBytes.
            while (bytes.Length > bounds.MaxBytes && runs.Count > 0)
            {
                if (TimedOut())
                {
                    return Failure("diagnostics_export_timeout", RunDiagnosticsExportStatus.TimedOut,
                        matching.Length, includedRuns, includedEvents, fileName);
                }

                var last = runs[^1] as JsonObject;
                var events = last?["events"] as JsonArray;
                if (events is { Count: > 0 })
                {
                    events.RemoveAt(events.Count - 1);
                    includedEvents = Math.Max(0, includedEvents - 1);
                    truncatedEvents = true;
                    truncatedBytes = true;
                }
                else
                {
                    runs.RemoveAt(runs.Count - 1);
                    includedRuns = Math.Max(0, includedRuns - 1);
                    truncatedRuns = true;
                    truncatedBytes = true;
                }

                UpdateAccounting();
                redacted = (JsonObject)DiagnosticEventRedactor.RedactTree(report)!;
                json = redacted.ToJsonString(s_exportJsonOptions);
                bytes = Encoding.UTF8.GetBytes(json);
            }

            if (bytes.Length > bounds.MaxBytes)
            {
                return Failure("diagnostics_export_max_bytes_too_small", RunDiagnosticsExportStatus.Failed,
                    matching.Length, includedRuns, includedEvents, fileName);
            }

            return new RunDiagnosticsExportResult
            {
                Status = RunDiagnosticsExportStatus.Ok,
                Json = json,
                Utf8Bytes = bytes,
                SchemaVersion = SchemaVersion,
                IncludedRuns = includedRuns,
                TotalMatchingRuns = matching.Length,
                IncludedEvents = includedEvents,
                TruncatedRuns = truncatedRuns,
                TruncatedEvents = truncatedEvents,
                TruncatedBytes = truncatedBytes,
                FileName = fileName
            };
        }
        catch (OperationCanceledException)
        {
            return Failure("diagnostics_export_timeout", RunDiagnosticsExportStatus.TimedOut);
        }
        catch (Exception)
        {
            // Diagnostics must never mask a primary business error or crash the host, and the
            // failure result must never echo ex.Message / ex.ToString() (they can contain secrets).
            return Failure("diagnostics_export_failed", RunDiagnosticsExportStatus.Failed);
        }
    }

    private static string BuildFileName(string projectName, string fallback, DateTimeOffset generatedAt)
    {
        var redactedProject = DiagnosticEventRedactor.RedactText(projectName,
            DiagnosticEventLimits.MaxIdentifierLength) ?? string.Empty;
        var safe = new string(redactedProject
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .ToArray()).Trim('_');
        if (safe.Length == 0)
        {
            safe = fallback;
        }

        if (safe.Length > 48)
        {
            safe = safe[..48];
        }

        return $"lethewake-diagnostics-{safe}-{generatedAt.UtcDateTime:yyyyMMdd-HHmmss}.json";
    }

    private static JsonObject ChooseRun(RunDiagnosticSummary run, int selectedEventCount,
        DateTimeOffset capturedAtUtc)
    {
        var events = SelectEvents(run, selectedEventCount);
        var node = BuildRunNode(run, events, capturedAtUtc);
        return (JsonObject)DiagnosticEventRedactor.RedactTree(node)!;
    }

    /// <summary>Selects up to <paramref name="count"/> events while always keeping the pinned first failure.</summary>
    private static List<DiagnosticEvent> SelectEvents(RunDiagnosticSummary run, int count)
    {
        var events = run.Events;
        if (count <= 0 || events.Count == 0)
        {
            return [];
        }

        if (count >= events.Count)
        {
            return events.ToList();
        }

        var firstError = FindFirstFailure(events);
        var prefix = events.Take(count).ToList();
        if (firstError is null ||
            prefix.Any(item => string.Equals(item.EventId, firstError.EventId, StringComparison.Ordinal)))
        {
            return prefix;
        }

        // Keep chronological order but reserve the last slot for the pinned first failure so an
        // event-count cap can never silently drop it.
        var selected = new List<DiagnosticEvent>(count) { firstError };
        for (var index = 0; index < events.Count && selected.Count < count; index++)
        {
            var item = events[index];
            if (!string.Equals(item.EventId, firstError.EventId, StringComparison.Ordinal))
            {
                selected.Add(item);
            }
        }

        selected.Sort((left, right) =>
        {
            var at = IndexOfEvent(events, left);
            var bt = IndexOfEvent(events, right);
            return at.CompareTo(bt);
        });
        return selected;
    }

    private static int IndexOfEvent(IReadOnlyList<DiagnosticEvent> events, DiagnosticEvent target)
    {
        for (var index = 0; index < events.Count; index++)
        {
            if (string.Equals(events[index].EventId, target.EventId, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return int.MaxValue;
    }

    private static DiagnosticEvent? FindFirstFailure(IReadOnlyList<DiagnosticEvent> events) =>
        events.FirstOrDefault(item =>
            item.ErrorCategory != DiagnosticErrorCategory.None || !string.IsNullOrWhiteSpace(item.ErrorCode));

    private static JsonObject BuildRunNode(RunDiagnosticSummary run, IReadOnlyList<DiagnosticEvent> events,
        DateTimeOffset capturedAtUtc)
    {
        var node = JsonSerializer.SerializeToNode(run, s_jsonOptions)!.AsObject();
        var windowStart = run.StartedAtUtc;
        var windowEnd = run.FinishedAtUtc ?? capturedAtUtc;
        var wallClockMs = Math.Max(0, (windowEnd - windowStart).TotalMilliseconds);

        node["events"] = JsonSerializer.SerializeToNode(events, s_jsonOptions)!.AsArray();
        node["eventCount"] = run.Events.Count;
        node["methodology"] = Methodology;
        node["windowStartUtc"] = JsonValue.Create(windowStart);
        node["windowEndUtc"] = JsonValue.Create(windowEnd);
        node["wallClockMs"] = wallClockMs;
        node["running"] = run.FinishedAtUtc is null;
        node["firstErrorEventId"] = TextNode(FindFirstFailure(run.Events)?.EventId);
        node["suggestionCodes"] = new JsonArray(SuggestionCodes(run, run.Events)
            .Select(code => (JsonNode?)JsonValue.Create(code)).ToArray());
        if (node["stageSummaries"] is JsonArray stages)
        {
            DecorateStages(stages, windowStart, windowEnd);
        }

        return node;
    }

    private static void DecorateStages(JsonArray stages, DateTimeOffset? windowStart, DateTimeOffset? windowEnd)
    {
        foreach (var item in stages)
        {
            if (item is JsonObject stage)
            {
                stage["methodology"] = Methodology;
                stage["windowStartUtc"] = DateNode(windowStart);
                stage["windowEndUtc"] = DateNode(windowEnd);
            }
        }
    }

    private static string[] SuggestionCodes(RunDiagnosticSummary run, IReadOnlyList<DiagnosticEvent> events)
    {
        if (run.FirstErrorCategory is null && string.IsNullOrWhiteSpace(run.FirstErrorCode))
        {
            return [];
        }

        var codes = new List<string>();
        switch (run.FirstErrorCategory)
        {
            case DiagnosticErrorCategory.Timeout or DiagnosticErrorCategory.Network:
                codes.Add("check_remote_state");
                codes.Add("retry_only_after_verification");
                break;
            case DiagnosticErrorCategory.Authentication or DiagnosticErrorCategory.Permission:
                codes.Add("check_credentials_permission");
                break;
            case DiagnosticErrorCategory.HttpStatus or DiagnosticErrorCategory.RemoteRejected:
                codes.Add("check_remote_state");
                codes.Add("inspect_redacted_summary");
                break;
            case DiagnosticErrorCategory.ResponseParse or DiagnosticErrorCategory.Format:
                codes.Add("inspect_redacted_summary");
                codes.Add("verify_target_capability");
                break;
            case DiagnosticErrorCategory.CountMismatch or DiagnosticErrorCategory.Validation:
                codes.Add("inspect_redacted_summary");
                codes.Add("do_not_force_success");
                break;
            case DiagnosticErrorCategory.Cancellation:
                codes.Add("inspect_timeline");
                break;
            case DiagnosticErrorCategory.LocalIo:
                codes.Add("inspect_redacted_summary");
                codes.Add("recheck_after_fix");
                break;
            default:
                codes.Add("check_remote_state");
                codes.Add("inspect_timeline");
                codes.Add("do_not_force_success");
                break;
        }

        if (events.Any(item =>
                string.Equals(item.RemoteState, "UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                (item.Summary is not null &&
                 item.Summary.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase))))
        {
            codes.Add("do_not_force_success");
        }

        return codes.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static JsonObject? RetentionNode(IRunDiagnosticsCollector? collector, string projectName)
    {
        if (collector is RunDiagnosticsCollector concrete)
        {
            return JsonSerializer.SerializeToNode(concrete.GetRetentionStats(projectName), s_jsonOptions)!.AsObject();
        }

        if (collector is null)
        {
            return null;
        }

        var runs = collector.ListRuns(projectName, int.MaxValue);
        return new JsonObject
        {
            ["retainedRuns"] = runs.Count,
            ["retainedEvents"] = runs.Sum(run => run.Events.Count),
            ["droppedEvents"] = runs.Sum(run => run.DroppedEvents),
            ["retentionScope"] = RunDiagnosticsCollector.RetentionScope
        };
    }

    private static JsonNode? TextNode(string? value) => value is null ? null : JsonValue.Create(value);

    private static JsonNode? DateNode(DateTimeOffset? value) => value is null ? null : JsonValue.Create(value.Value);
}
