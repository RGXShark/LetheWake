using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Host.Cli;

internal enum DiagnosticsReportLoadStatus
{
    Ok,
    InvalidInput,
    TimedOut,
    ExportFailed
}

/// <summary>
/// Result of reading, re-redacting and bounded-trimming an external diagnostics report.
/// Input problems use <see cref="DiagnosticsReportLoadStatus.InvalidInput"/>; only a timeout or a
/// report that cannot fit the requested byte budget is a non-input (exit code 1) failure.
/// </summary>
internal sealed record DiagnosticsReportLoadResult
{
    public DiagnosticsReportLoadStatus Status { get; init; } = DiagnosticsReportLoadStatus.InvalidInput;
    public string? ErrorCode { get; init; }
    public JsonObject? Report { get; init; }
    public string Json { get; init; } = "{}";
    public byte[] Utf8Bytes { get; init; } = [];
    public int SchemaVersion { get; init; } = RunDiagnosticsExporter.SchemaVersion;
    public int MatchingRuns { get; init; }
    public int IncludedRuns { get; init; }
    public int IncludedEvents { get; init; }
    public bool TruncatedRuns { get; init; }
    public bool TruncatedEvents { get; init; }
    public bool TruncatedBytes { get; init; }
    public bool Succeeded => Status == DiagnosticsReportLoadStatus.Ok;
    public bool TimedOut => Status == DiagnosticsReportLoadStatus.TimedOut;
    public bool Truncated => TruncatedRuns || TruncatedEvents || TruncatedBytes;
}

internal sealed record DiagnosticsReportWriteResult
{
    public bool Succeeded { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? FullPath { get; init; }
    public int BytesWritten { get; init; }
}

/// <summary>
/// Pure file-safety helpers for the CLI diagnostics bridge. Writes never overwrite an existing
/// target and use a same-directory uniquely named temporary file that is moved into place with
/// <c>overwrite: false</c>. Reads treat the file as hostile: size, shape, schema version and the
/// exact project name are validated before the entire tree is re-redacted and bounded again.
/// </summary>
internal static class DiagnosticsReportFileStore
{
    internal const string FileExistsCode = "diagnostics_file_exists";
    internal const string WriteFailedCode = "diagnostics_write_failed";
    internal const string InputNotFoundCode = "diagnostics_input_not_found";
    internal const string InputUnreadableCode = "diagnostics_input_unreadable";
    internal const string InputTooLargeCode = "diagnostics_input_too_large";
    internal const string InputInvalidCode = "diagnostics_input_invalid";
    internal const string InputVersionUnsupportedCode = "diagnostics_input_version_unsupported";
    internal const string ProjectMismatchCode = "diagnostics_project_mismatch";
    internal const string InputTimeoutCode = "diagnostics_input_timeout";
    internal const string ReportTooSmallCode = "diagnostics_export_max_bytes_too_small";

    private static readonly JsonSerializerOptions s_compactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Writes <paramref name="utf8Bytes"/> through a unique sibling temp file
    /// <c>&lt;fileName&gt;.&lt;Guid:N&gt;.tmp</c> and atomically renames it without replacing an
    /// existing target. Every failure (including cancellation) removes this call's temp file.
    /// </summary>
    internal static async Task<DiagnosticsReportWriteResult> WriteAtomicNoOverwriteAsync(
        string targetPath,
        byte[] utf8Bytes,
        CancellationToken ct)
    {
        if (utf8Bytes is null)
        {
            return WriteFailure(null, WriteFailedCode, "bytes_required");
        }

        string? tempPath = null;
        string? fullPath = null;
        try
        {
            if (ct.IsCancellationRequested)
            {
                return WriteFailure(null, WriteFailedCode, "cancelled");
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return WriteFailure(null, WriteFailedCode, "invalid_target_path");
            }

            try
            {
                fullPath = Path.GetFullPath(targetPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                           or SecurityException)
            {
                return WriteFailure(null, WriteFailedCode, ex.Message);
            }

            if (Directory.Exists(fullPath))
            {
                return WriteFailure(fullPath, WriteFailedCode, "target_is_directory");
            }

            if (File.Exists(fullPath))
            {
                return WriteFailure(fullPath, FileExistsCode, "target_exists");
            }

            var fileName = Path.GetFileName(fullPath);
            var parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(parent))
            {
                return WriteFailure(fullPath, WriteFailedCode, "invalid_target_path");
            }

            Directory.CreateDirectory(parent);
            tempPath = Path.Combine(parent, fileName + "." + Guid.NewGuid().ToString("N") + ".tmp");

            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await stream.WriteAsync(utf8Bytes.AsMemory(), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, fullPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                return WriteFailure(fullPath, FileExistsCode, "target_exists");
            }
            catch (UnauthorizedAccessException) when (File.Exists(fullPath))
            {
                return WriteFailure(fullPath, FileExistsCode, "target_exists");
            }

            tempPath = null;
            return new DiagnosticsReportWriteResult
            {
                Succeeded = true,
                FullPath = fullPath,
                BytesWritten = utf8Bytes.Length
            };
        }
        catch (OperationCanceledException)
        {
            return WriteFailure(fullPath, WriteFailedCode, "cancelled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or SecurityException)
        {
            if (fullPath is not null && File.Exists(fullPath))
            {
                return WriteFailure(fullPath, FileExistsCode, "target_exists");
            }

            return WriteFailure(fullPath, WriteFailedCode, ex.Message);
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort cleanup must never hide the primary write/sync failure.
                }
            }
        }
    }

    /// <summary>
    /// Reads a report from disk as untrusted input. The file must be a regular readable file within
    /// <paramref name="maxBytes"/> (never above the exporter hard ceiling), valid JSON root object,
    /// schemaVersion 1, with a projectName equal (Ordinal) to <paramref name="expectedProjectName"/>
    /// and an array of object runs. The full tree is then passed through
    /// <see cref="DiagnosticEventRedactor.RedactTree"/> before table filtering, run/event limits,
    /// byte-budget trimming and honest accounting.
    /// </summary>
    internal static DiagnosticsReportLoadResult LoadAndValidateReport(
        string inputPath,
        string expectedProjectName,
        string? tableFilter,
        int maxBytes,
        int timeoutMs,
        CancellationToken ct,
        int maxRuns = RunDiagnosticsExporter.MaximumMaxRuns,
        int maxEvents = RunDiagnosticsExporter.MaximumMaxEvents)
    {
        var started = Stopwatch.GetTimestamp();
        var effectiveMaxBytes = Math.Min(Math.Max(0, maxBytes), RunDiagnosticsExporter.MaximumMaxBytes);
        var timeout = Math.Max(0, timeoutMs);

        bool TimedOut() => ct.IsCancellationRequested || timeout <= 0 ||
                           Stopwatch.GetElapsedTime(started).TotalMilliseconds > timeout;

        DiagnosticsReportLoadResult Failed(string code,
            DiagnosticsReportLoadStatus status = DiagnosticsReportLoadStatus.InvalidInput) => new()
        {
            Status = status,
            ErrorCode = code
        };

        if (TimedOut())
        {
            return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return Failed(InputNotFoundCode);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(inputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException
                                       or SecurityException)
        {
            return Failed(InputNotFoundCode);
        }

        if (Directory.Exists(fullPath))
        {
            return Failed(InputUnreadableCode);
        }

        if (!File.Exists(fullPath))
        {
            return Failed(InputNotFoundCode);
        }

        long length;
        try
        {
            length = new FileInfo(fullPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or SecurityException)
        {
            return Failed(InputUnreadableCode);
        }

        if (length > effectiveMaxBytes)
        {
            return Failed(InputTooLargeCode);
        }

        if (TimedOut())
        {
            return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
        }

        byte[] utf8Bytes;
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.SequentialScan);
            long openedLength;
            try
            {
                openedLength = stream.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return Failed(InputUnreadableCode);
            }

            if (openedLength > effectiveMaxBytes)
            {
                return Failed(InputTooLargeCode);
            }

            using var memory = new MemoryStream((int)Math.Min(openedLength, effectiveMaxBytes));
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (TimedOut())
                {
                    return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
                }

                total += read;
                if (total > effectiveMaxBytes)
                {
                    return Failed(InputTooLargeCode);
                }

                memory.Write(chunk, 0, read);
            }

            if (TimedOut())
            {
                return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
            }

            utf8Bytes = memory.ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failed(InputNotFoundCode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or SecurityException)
        {
            return Failed(InputUnreadableCode);
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(new ReadOnlySpan<byte>(utf8Bytes), null,
                new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return Failed(InputInvalidCode);
        }

        if (TimedOut())
        {
            return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
        }

        if (parsed is not JsonObject root)
        {
            return Failed(InputInvalidCode);
        }

        if (!TryGetInt(root["schemaVersion"], out var schemaVersion) ||
            schemaVersion != RunDiagnosticsExporter.SchemaVersion)
        {
            return Failed(InputVersionUnsupportedCode);
        }

        if (!TryGetString(root["projectName"], out var projectName) ||
            string.IsNullOrWhiteSpace(projectName) ||
            !string.Equals(projectName, expectedProjectName, StringComparison.Ordinal))
        {
            return Failed(ProjectMismatchCode);
        }

        if (root["runs"] is not JsonArray inputRuns)
        {
            return Failed(InputInvalidCode);
        }

        foreach (var item in inputRuns)
        {
            if (item is not JsonObject)
            {
                return Failed(InputInvalidCode);
            }
        }

        if (TimedOut())
        {
            return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
        }

        JsonObject redacted;
        try
        {
            if (DiagnosticEventRedactor.RedactTree(root) is not JsonObject redactedRoot)
            {
                return Failed(InputInvalidCode);
            }

            redacted = redactedRoot;
        }
        catch (Exception)
        {
            return Failed(InputInvalidCode);
        }

        if (TimedOut())
        {
            return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
        }

        try
        {
            var originalTable = TryGetString(redacted["tableName"], out var tableText) ? tableText : null;
            var normalizedFilter = string.IsNullOrWhiteSpace(tableFilter) ? null : tableFilter.Trim();
            var matching = new List<JsonObject>();
            if (redacted["runs"] is not JsonArray redactedRuns)
            {
                return Failed(InputInvalidCode);
            }

            foreach (var item in redactedRuns)
            {
                if (item is not JsonObject run)
                {
                    return Failed(InputInvalidCode);
                }

                if (normalizedFilter is null ||
                    (TryGetString(run["tableName"], out var runTable) &&
                     string.Equals(runTable, normalizedFilter, StringComparison.OrdinalIgnoreCase)))
                {
                    matching.Add(run);
                }
            }

            var originalCounts = redacted["counts"] as JsonObject;
            var declaredMatchingRuns = TryGetInt(originalCounts?["matchingRuns"], out var declaredRuns)
                ? Math.Max(0, declaredRuns)
                : matching.Count;
            var matchingEventCount = 0;
            foreach (var run in matching)
            {
                matchingEventCount += (run["events"] as JsonArray)?.Count ?? 0;
            }

            var declaredMatchingEvents = TryGetInt(originalCounts?["matchingEvents"], out var declaredEvents)
                ? Math.Max(0, declaredEvents)
                : matchingEventCount;
            var sameScope = normalizedFilter is null ||
                            (originalTable is not null &&
                             string.Equals(originalTable, normalizedFilter, StringComparison.OrdinalIgnoreCase));
            var totalMatching = matching.Count;
            if (sameScope && declaredMatchingRuns > totalMatching)
            {
                totalMatching = declaredMatchingRuns;
            }

            var totalMatchingEvents = sameScope && declaredMatchingEvents > matchingEventCount
                ? declaredMatchingEvents
                : matchingEventCount;

            var baseTruncatedRuns = false;
            var baseTruncatedEvents = false;
            var baseTruncatedBytes = false;
            if (sameScope && redacted["truncated"] is JsonObject inputTruncated)
            {
                baseTruncatedRuns = TryGetBool(inputTruncated["runs"], out var tr) && tr;
                baseTruncatedEvents = TryGetBool(inputTruncated["events"], out var te) && te;
                baseTruncatedBytes = TryGetBool(inputTruncated["bytes"], out var tb) && tb;
            }
            else if (sameScope && redacted["truncated"] is JsonValue truncatedFlag &&
                     TryGetBool(truncatedFlag, out var flag))
            {
                baseTruncatedRuns = flag;
                baseTruncatedEvents = flag;
                baseTruncatedBytes = flag;
            }

            DateTimeOffset? windowStart = null;
            DateTimeOffset? windowEnd = null;
            foreach (var run in matching)
            {
                if (!TryGetDate(run["startedAtUtc"], out var runStart))
                {
                    continue;
                }

                if (windowStart is null || runStart < windowStart.Value)
                {
                    windowStart = runStart;
                }

                var runEnd = TryGetDate(run["finishedAtUtc"], out var finished) ? finished : runStart;
                if (windowEnd is null || runEnd > windowEnd.Value)
                {
                    windowEnd = runEnd;
                }
            }

            var maxRunCount = Math.Max(0, maxRuns);
            var selectedRuns = new List<JsonObject>();
            for (var index = 0; index < matching.Count && index < maxRunCount; index++)
            {
                selectedRuns.Add((JsonObject)matching[index].DeepClone());
            }

            var truncatedRuns = baseTruncatedRuns || totalMatching > selectedRuns.Count;
            var truncatedEvents = baseTruncatedEvents;
            var truncatedBytes = baseTruncatedBytes;
            var remainingEvents = Math.Max(0, maxEvents);
            foreach (var run in selectedRuns)
            {
                if (TimedOut())
                {
                    return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
                }

                var runEvents = run["events"] as JsonArray;
                var available = runEvents?.Count ?? 0;
                if (TryGetInt(run["eventCount"], out var declaredEventCount) &&
                    declaredEventCount > available)
                {
                    truncatedEvents = true;
                }

                var allowed = Math.Min(available, remainingEvents);
                if (runEvents is not null && allowed < available)
                {
                    KeepSelectedEvents(runEvents, allowed,
                        TryGetString(run["firstErrorEventId"], out var pinnedId) ? pinnedId : null);
                    truncatedEvents = true;
                }

                remainingEvents -= allowed;
            }

            redacted["runs"] = new JsonArray();
            redacted["source"] = "report_file";
            redacted["methodology"] = RunDiagnosticsExporter.Methodology;
            redacted["schemaVersion"] = RunDiagnosticsExporter.SchemaVersion;
            if (normalizedFilter is not null)
            {
                redacted["tableName"] = JsonValue.Create(normalizedFilter);
            }

            if (windowStart is null)
            {
                redacted["windowStartUtc"] = null;
            }
            else
            {
                redacted["windowStartUtc"] = JsonValue.Create(windowStart.Value);
            }

            if (windowEnd is null)
            {
                redacted["windowEndUtc"] = null;
            }
            else
            {
                redacted["windowEndUtc"] = JsonValue.Create(windowEnd.Value);
            }

            redacted["limits"] = new JsonObject
            {
                ["maxRuns"] = Math.Max(0, maxRuns),
                ["maxEvents"] = Math.Max(0, maxEvents),
                ["maxBytes"] = effectiveMaxBytes,
                ["timeoutMs"] = timeoutMs
            };

            var includedRuns = 0;
            var includedEvents = 0;

            void UpdateAccounting()
            {
                redacted["counts"] = new JsonObject
                {
                    ["matchingRuns"] = totalMatching,
                    ["includedRuns"] = includedRuns,
                    ["matchingEvents"] = totalMatchingEvents,
                    ["includedEvents"] = includedEvents
                };
                redacted["truncated"] = new JsonObject
                {
                    ["runs"] = truncatedRuns,
                    ["events"] = truncatedEvents,
                    ["bytes"] = truncatedBytes,
                    ["any"] = truncatedRuns || truncatedEvents || truncatedBytes
                };
                // Additive aliases make the loaded report self-describing for callers that use the
                // existing summary vocabulary (totalRuns/includedRuns/includedEvents/truncated).
                redacted["totalRuns"] = totalMatching;
                redacted["includedRuns"] = includedRuns;
                redacted["includedEvents"] = includedEvents;
            }

            UpdateAccounting();
            if (TimedOut())
            {
                return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
            }

            var skeletonBytes = Utf8ByteCount(redacted);
            if (skeletonBytes > effectiveMaxBytes)
            {
                if (redacted["metrics"] is JsonObject metrics &&
                    metrics["stageSummaries"] is JsonArray)
                {
                    metrics["stageSummaries"] = new JsonArray();
                    truncatedBytes = true;
                    UpdateAccounting();
                    skeletonBytes = Utf8ByteCount(redacted);
                }

                if (skeletonBytes > effectiveMaxBytes && redacted.ContainsKey("metrics"))
                {
                    redacted.Remove("metrics");
                    truncatedBytes = true;
                    UpdateAccounting();
                    skeletonBytes = Utf8ByteCount(redacted);
                }

                if (skeletonBytes > effectiveMaxBytes)
                {
                    return Failed(ReportTooSmallCode, DiagnosticsReportLoadStatus.ExportFailed);
                }
            }

            var availableBytes = effectiveMaxBytes - skeletonBytes;
            var runsNode = (JsonArray)redacted["runs"]!;
            foreach (var sourceRun in selectedRuns)
            {
                if (TimedOut())
                {
                    return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
                }

                var allowed = (sourceRun["events"] as JsonArray)?.Count ?? 0;
                var pinnedId = TryGetString(sourceRun["firstErrorEventId"], out var firstErrorId)
                    ? firstErrorId
                    : null;
                JsonObject? chosen = null;
                var chosenCount = 0;
                var chosenCost = 0;
                var low = 0;
                var high = allowed;
                while (low <= high)
                {
                    if (TimedOut())
                    {
                        return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
                    }

                    var mid = low + ((high - low) / 2);
                    var candidate = BuildRunWithEvents(sourceRun, mid, pinnedId);
                    var cost = Utf8ByteCount(candidate) + (includedRuns > 0 ? 1 : 0);
                    if (cost <= availableBytes)
                    {
                        chosen = candidate;
                        chosenCount = mid;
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
                    truncatedRuns = true;
                    truncatedBytes = true;
                    break;
                }

                runsNode.Add(chosen);
                availableBytes -= chosenCost;
                includedRuns++;
                includedEvents += chosenCount;
                if (chosenCount < allowed)
                {
                    truncatedEvents = true;
                    truncatedBytes = true;
                }
            }

            if (includedRuns < selectedRuns.Count)
            {
                truncatedRuns = true;
            }

            if (includedRuns < totalMatching)
            {
                truncatedRuns = true;
            }

            UpdateAccounting();
            var json = SerializeCompact(redacted);
            var byteCount = Encoding.UTF8.GetByteCount(json);

            // Defensive exact-byte trim for digit growth in the aggregate counters.
            while (byteCount > effectiveMaxBytes && runsNode.Count > 0)
            {
                if (TimedOut())
                {
                    return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
                }

                var last = runsNode[^1] as JsonObject;
                var lastEvents = last?["events"] as JsonArray;
                if (lastEvents is { Count: > 0 })
                {
                    lastEvents.RemoveAt(lastEvents.Count - 1);
                    includedEvents = Math.Max(0, includedEvents - 1);
                    truncatedEvents = true;
                    truncatedBytes = true;
                }
                else
                {
                    runsNode.RemoveAt(runsNode.Count - 1);
                    includedRuns = Math.Max(0, includedRuns - 1);
                    truncatedRuns = true;
                    truncatedBytes = true;
                }

                UpdateAccounting();
                json = SerializeCompact(redacted);
                byteCount = Encoding.UTF8.GetByteCount(json);
            }

            if (byteCount > effectiveMaxBytes)
            {
                return Failed(ReportTooSmallCode, DiagnosticsReportLoadStatus.ExportFailed);
            }

            var outputBytes = Encoding.UTF8.GetBytes(json);
            return new DiagnosticsReportLoadResult
            {
                Status = DiagnosticsReportLoadStatus.Ok,
                Report = redacted,
                Json = json,
                Utf8Bytes = outputBytes,
                SchemaVersion = RunDiagnosticsExporter.SchemaVersion,
                MatchingRuns = totalMatching,
                IncludedRuns = includedRuns,
                IncludedEvents = includedEvents,
                TruncatedRuns = truncatedRuns,
                TruncatedEvents = truncatedEvents,
                TruncatedBytes = truncatedBytes
            };
        }
        catch (Exception)
        {
            if (TimedOut())
            {
                return Failed(InputTimeoutCode, DiagnosticsReportLoadStatus.TimedOut);
            }

            return Failed(InputInvalidCode);
        }
    }

    /// <summary>
    /// Fits an exporter-shaped tree (already redacted) into the given compact UTF-8 byte budget.
    /// Used after adding source/hint fields to an in-memory preview; it first drops optional metrics
    /// detail and then removes trailing events/runs while keeping counts, truncated flags and any
    /// existing pinned-event selection consistent.
    /// </summary>
    internal static bool TryFitReportToBytes(JsonObject report, int maxBytes, CancellationToken ct,
        out string json, out byte[] bytes)
    {
        json = string.Empty;
        bytes = [];
        var counts = report["counts"] as JsonObject;
        var matchingRuns = TryGetInt(counts?["matchingRuns"], out var declaredRuns)
            ? Math.Max(0, declaredRuns)
            : (report["runs"] as JsonArray)?.Count ?? 0;
        var matchingEvents = TryGetInt(counts?["matchingEvents"], out var declaredEvents)
            ? Math.Max(0, declaredEvents)
            : 0;
        var includedRuns = TryGetInt(counts?["includedRuns"], out var declaredIncludedRuns)
            ? Math.Max(0, declaredIncludedRuns)
            : (report["runs"] as JsonArray)?.Count ?? 0;
        var includedEvents = TryGetInt(counts?["includedEvents"], out var declaredIncludedEvents)
            ? Math.Max(0, declaredIncludedEvents)
            : CountEvents(report);

        var truncatedRuns = false;
        var truncatedEvents = false;
        var truncatedBytes = false;
        if (report["truncated"] is JsonObject truncated)
        {
            truncatedRuns = TryGetBool(truncated["runs"], out var tr) && tr;
            truncatedEvents = TryGetBool(truncated["events"], out var te) && te;
            truncatedBytes = TryGetBool(truncated["bytes"], out var tb) && tb;
        }
        else if (report["truncated"] is JsonValue truncatedFlag &&
                 TryGetBool(truncatedFlag, out var any))
        {
            truncatedRuns = any;
            truncatedEvents = any;
            truncatedBytes = any;
        }

        void ApplyAccounting()
        {
            report["counts"] = new JsonObject
            {
                ["matchingRuns"] = matchingRuns,
                ["includedRuns"] = includedRuns,
                ["matchingEvents"] = matchingEvents,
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

        ApplyAccounting();
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            json = SerializeCompact(report);
            var count = Encoding.UTF8.GetByteCount(json);
            if (count <= maxBytes)
            {
                bytes = Encoding.UTF8.GetBytes(json);
                return true;
            }

            if (report["metrics"] is JsonObject metrics &&
                metrics["stageSummaries"] is JsonArray)
            {
                metrics["stageSummaries"] = new JsonArray();
                truncatedBytes = true;
                ApplyAccounting();
                continue;
            }

            if (report.ContainsKey("metrics"))
            {
                report.Remove("metrics");
                truncatedBytes = true;
                ApplyAccounting();
                continue;
            }

            var runs = report["runs"] as JsonArray;
            if (runs is null || runs.Count == 0)
            {
                return false;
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

            ApplyAccounting();
        }
    }

    internal static string SerializeCompact(JsonObject report) => report.ToJsonString(s_compactJson);

    private static DiagnosticsReportWriteResult WriteFailure(string? fullPath, string code, string? detail) => new()
    {
        Succeeded = false,
        ErrorCode = code,
        ErrorMessage = detail,
        FullPath = fullPath
    };

    private static int CountEvents(JsonObject report)
    {
        var total = 0;
        if (report["runs"] is JsonArray runs)
        {
            foreach (var item in runs)
            {
                total += (item?["events"] as JsonArray)?.Count ?? 0;
            }
        }

        return total;
    }

    private static int Utf8ByteCount(JsonObject node) => Encoding.UTF8.GetByteCount(SerializeCompact(node));

    private static JsonObject BuildRunWithEvents(JsonObject run, int count, string? pinnedEventId)
    {
        var candidate = (JsonObject)run.DeepClone();
        if (candidate["events"] is JsonArray events)
        {
            KeepSelectedEvents(events, count, pinnedEventId);
        }

        return candidate;
    }

    /// <summary>
    /// Keeps at most <paramref name="count"/> events in chronological order. When the pinned first
    /// error event would fall outside the prefix it takes the last kept slot instead, matching the
    /// exporter's selection rule.
    /// </summary>
    private static void KeepSelectedEvents(JsonArray events, int count, string? pinnedEventId)
    {
        if (count >= events.Count)
        {
            return;
        }

        if (count <= 0)
        {
            events.Clear();
            return;
        }

        var keep = new HashSet<int>();
        for (var index = 0; index < count; index++)
        {
            keep.Add(index);
        }

        if (!string.IsNullOrWhiteSpace(pinnedEventId))
        {
            var pinnedIndex = -1;
            for (var index = 0; index < events.Count; index++)
            {
                if (events[index] is JsonObject item &&
                    TryGetString(item["eventId"], out var eventId) &&
                    string.Equals(eventId, pinnedEventId, StringComparison.Ordinal))
                {
                    pinnedIndex = index;
                    break;
                }
            }

            if (pinnedIndex >= count)
            {
                keep.Remove(count - 1);
                keep.Add(pinnedIndex);
            }
        }

        for (var index = events.Count - 1; index >= 0; index--)
        {
            if (!keep.Contains(index))
            {
                events.RemoveAt(index);
            }
        }
    }

    private static bool TryGetString(JsonNode? node, out string? value)
    {
        value = null;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<JsonElement>(out var element))
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                value = element.GetString();
                return true;
            }

            return false;
        }

        if (jsonValue.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }

        return false;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<JsonElement>(out var element))
        {
            if (element.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            if (element.TryGetInt32(out value))
            {
                return true;
            }

            if (element.TryGetInt64(out var longValue) && longValue >= int.MinValue &&
                longValue <= int.MaxValue)
            {
                value = (int)longValue;
                return true;
            }

            return false;
        }

        if (jsonValue.TryGetValue<int>(out value))
        {
            return true;
        }

        if (jsonValue.TryGetValue<long>(out var numeric) && numeric >= int.MinValue &&
            numeric <= int.MaxValue)
        {
            value = (int)numeric;
            return true;
        }

        return false;
    }

    private static bool TryGetBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<JsonElement>(out var element))
        {
            if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = element.GetBoolean();
                return true;
            }

            return false;
        }

        return jsonValue.TryGetValue<bool>(out value);
    }

    private static bool TryGetDate(JsonNode? node, out DateTimeOffset value)
    {
        value = default;
        if (TryGetString(node, out var text) && !string.IsNullOrWhiteSpace(text) &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out value))
        {
            return true;
        }

        return node is JsonValue jsonValue && jsonValue.TryGetValue<DateTimeOffset>(out value);
    }
}
