using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;

namespace LetheWake.Host.Cli;

internal static partial class Program
{
    private static readonly JsonSerializerOptions s_diagJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static partial void CreateW3CliRunDiagnostics(LetheWakeConfig config, ref IRunDiagnosticsCollector? collector)
    {
        if (collector is null)
        {
            collector = new RunDiagnosticsCollector();
        }
    }

    static partial void TryDispatchW3Diagnostics(CliCommandContext ctx, ref Task<int>? task)
    {
        if (ctx.Args.Length < 2 || ctx.Args[1].StartsWith('-'))
        {
            PrintDiagUsage(ctx.Language);
            task = Task.FromResult(2);
            return;
        }

        var sub = ctx.Args[1].ToLowerInvariant();
        switch (sub)
        {
            case "summary":
                task = DiagSummaryAsync(ctx);
                break;
            case "export":
                task = DiagExportAsync(ctx);
                break;
            case "-h":
            case "--help":
            case "help":
                PrintDiagUsage(ctx.Language);
                task = Task.FromResult(0);
                break;
            default:
                Console.Error.WriteLine(Messages.Format(ctx.Language, "w3.diagnostics.cli.unknownSubcommand", sub,
                    Messages.Get(ctx.Language, "w3.diagnostics.cli.usage")));
                task = Task.FromResult(2);
                break;
        }
    }

    private static void PrintDiagUsage(AppLanguage lang)
    {
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.usage"));
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.usage.summary"));
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.usage.export"));
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.outUsage"));
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.inputUsage"));
    }

    private static Task<int> DiagSummaryAsync(CliCommandContext ctx)
    {
        var lang = ctx.Language;
        var args = ctx.Args;
        var json = HasDiagFlag(args, "--json");
        var limit = 20;
        if (TryDiagOption(args, "--limit", out var limitRaw))
        {
            if (!int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) ||
                limit is < 1 or > 200)
            {
                Console.Error.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.limitInvalid"));
                return Task.FromResult(2);
            }
        }

        if (!TryReadOptionalPathOption(args, "--input", out var inputPath, out _))
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.inputMissingValue"));
            return Task.FromResult(2);
        }

        if (inputPath is not null)
        {
            return Task.FromResult(DiagSummaryFromInput(ctx, inputPath, json, limit));
        }

        var capturedAt = DateTimeOffset.UtcNow;
        JsonObject node;
        try
        {
            node = RunDiagnosticsExporter.DescribeRuns(ctx.RunDiagnostics, ctx.Config.ProjectName, ctx.TableFilter,
                limit, capturedAt);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.exportFailed", ex.Message));
            return Task.FromResult(1);
        }

        // This view is deliberately the current CLI process memory, never historical sync data.
        node["source"] = "process_memory";
        node["hint"] = Messages.Get(lang, "w3.diagnostics.cli.scopeHintText");
        if (json)
        {
            Console.WriteLine(node.ToJsonString(s_diagJsonOptions));
            return Task.FromResult(0);
        }

        Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.summaryTitle", ctx.Config.ProjectName,
            ctx.TableFilter ?? Messages.Get(lang, "w3.diagnostics.cli.allTables")));
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.retention"));
        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.scopeHintText"));
        var runs = node["runs"] as JsonArray;
        if (runs is null || runs.Count == 0)
        {
            Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.empty"));
            return Task.FromResult(0);
        }

        foreach (var item in runs)
        {
            if (item is not JsonObject run)
            {
                continue;
            }

            WriteSummaryRun(lang, run, includeFirstErrorDetails: false);
            WriteSummaryStages(lang, run);
        }

        return Task.FromResult(0);
    }

    private static int DiagSummaryFromInput(CliCommandContext ctx, string inputPath, bool json, int limit)
    {
        var lang = ctx.Language;
        var args = ctx.Args;
        if (!TryDiagBoundedInt(args, "--max-bytes", RunDiagnosticsExporter.MinimumMaxBytes,
                RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.MaximumMaxBytes, lang, out var maxBytes) ||
            !TryDiagBoundedInt(args, "--timeout-ms", RunDiagnosticsExporter.MinimumTimeoutMs,
                RunDiagnosticsExporter.MaximumTimeoutMs, RunDiagnosticsExporter.DefaultTimeoutMs, lang, out var timeoutMs) ||
            !TryDiagBoundedInt(args, "--max-events", 0, RunDiagnosticsExporter.MaximumMaxEvents,
                RunDiagnosticsExporter.MaximumMaxEvents, lang, out var maxEvents) ||
            !TryDiagBoundedInt(args, "--max-runs", 1, RunDiagnosticsExporter.MaximumMaxRuns,
                RunDiagnosticsExporter.MaximumMaxRuns, lang, out var maxRuns))
        {
            return 2;
        }

        var effectiveMaxRuns = Math.Min(limit, maxRuns);
        var loaded = DiagnosticsReportFileStore.LoadAndValidateReport(inputPath, ctx.Config.ProjectName,
            ctx.TableFilter, maxBytes, timeoutMs, ctx.CancellationToken, effectiveMaxRuns, maxEvents);
        if (!loaded.Succeeded)
        {
            return WriteInputFailure(lang, inputPath, loaded);
        }

        var node = BuildFileSummaryNode(ctx, loaded, lang);
        if (json)
        {
            Console.WriteLine(node.ToJsonString(s_diagJsonOptions));
            return 0;
        }

        Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.summaryTitle", ctx.Config.ProjectName,
            ctx.TableFilter ?? Messages.Get(lang, "w3.diagnostics.cli.allTables")));
        var source = loaded.Report!;
        var retentionScope = DiagText(source["retentionScope"]);
        if (string.IsNullOrWhiteSpace(retentionScope))
        {
            retentionScope = RunDiagnosticsCollector.RetentionScope;
        }

        Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.inputFileScope", inputPath, retentionScope));
        if (node["runs"] is not JsonArray runs || runs.Count == 0)
        {
            Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.inputEmpty"));
            return 0;
        }

        foreach (var item in runs)
        {
            if (item is not JsonObject run)
            {
                continue;
            }

            WriteSummaryRun(lang, run, includeFirstErrorDetails: true);
            WriteSummaryStages(lang, run);
        }

        return 0;
    }

    private static JsonObject BuildFileSummaryNode(CliCommandContext ctx, DiagnosticsReportLoadResult loaded,
        AppLanguage lang)
    {
        var source = loaded.Report!;
        var summaryRuns = new JsonArray();
        if (source["runs"] is JsonArray sourceRuns)
        {
            foreach (var item in sourceRuns)
            {
                if (item is not JsonObject run)
                {
                    continue;
                }

                var copy = (JsonObject)run.DeepClone();
                // The existing summary contract is summary-only; detailed events belong to export.
                copy["events"] = new JsonArray();
                summaryRuns.Add(copy);
            }
        }

        var generatedAt = source["generatedAtUtc"]?.DeepClone() ??
                          JsonValue.Create(DateTimeOffset.UtcNow);
        var retentionScope = source["retentionScope"]?.DeepClone() ??
                             JsonValue.Create(RunDiagnosticsCollector.RetentionScope);
        return new JsonObject
        {
            ["schemaVersion"] = RunDiagnosticsExporter.SchemaVersion,
            ["generatedAtUtc"] = generatedAt,
            ["projectName"] = JsonValue.Create(ctx.Config.ProjectName),
            ["tableName"] = source["tableName"]?.DeepClone(),
            ["methodology"] = RunDiagnosticsExporter.Methodology,
            ["retentionScope"] = retentionScope,
            ["retention"] = source["retention"]?.DeepClone(),
            ["source"] = "report_file",
            ["hint"] = Messages.Get(lang, "w3.diagnostics.cli.scopeHintReportFile"),
            ["totalRuns"] = loaded.MatchingRuns,
            ["includedRuns"] = loaded.IncludedRuns,
            ["includedEvents"] = loaded.IncludedEvents,
            ["windowStartUtc"] = source["windowStartUtc"]?.DeepClone(),
            ["windowEndUtc"] = source["windowEndUtc"]?.DeepClone(),
            ["truncated"] = loaded.Truncated,
            ["truncatedRuns"] = loaded.TruncatedRuns,
            ["truncatedEvents"] = loaded.TruncatedEvents,
            ["truncatedBytes"] = loaded.TruncatedBytes,
            ["runs"] = summaryRuns
        };
    }

    private static void WriteSummaryRun(AppLanguage lang, JsonObject run, bool includeFirstErrorDetails)
    {
        var runId = DiagText(run["runId"]);
        var state = run["running"]?.GetValue<bool>() == true
            ? Messages.Get(lang, "w3.diagnostics.status.running")
            : run["succeeded"]?.GetValue<bool>() == true
                ? Messages.Get(lang, "w3.diagnostics.status.succeeded")
                : Messages.Get(lang, "w3.diagnostics.status.failed");
        var table = DiagText(run["tableName"]);
        var wall = DiagNumber(run["wallClockMs"], "0.###");
        var firstError = DiagText(run["firstErrorCode"]);
        if (string.IsNullOrWhiteSpace(firstError))
        {
            firstError = Messages.Get(lang, "w3.diagnostics.cli.noFirstError");
        }

        Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.runLine", runId, state, table, wall,
            firstError));
        if (!includeFirstErrorDetails)
        {
            return;
        }

        var firstErrorSummary = DiagText(run["firstErrorSummary"]);
        if (string.IsNullOrWhiteSpace(firstErrorSummary))
        {
            firstErrorSummary = Messages.Get(lang, "w3.diagnostics.cli.noFirstError");
        }

        Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.inputRunDetail", firstErrorSummary,
            DiagInteger(run["rowsRead"]), DiagInteger(run["rowsLoaded"])));
    }

    private static void WriteSummaryStages(AppLanguage lang, JsonObject run)
    {
        if (run["stageSummaries"] is not JsonArray stages)
        {
            return;
        }

        foreach (var stageItem in stages)
        {
            if (stageItem is not JsonObject stage)
            {
                continue;
            }

            var stageName = StageLabel(lang, DiagText(stage["stage"]));
            if (stage["collected"]?.GetValue<bool>() != true ||
                (stage["sampleCount"]?.GetValue<int>() ?? 0) <= 0)
            {
                Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.stageNotCollected", stageName));
                continue;
            }

            Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.stageLine", stageName,
                DiagInteger(stage["sampleCount"]), DiagNumber(stage["p50Ms"], "0.###"),
                DiagNumber(stage["p95Ms"], "0.###"), DiagNumber(stage["p99Ms"], "0.###"),
                DiagNumber(stage["totalDurationMs"], "0.###"), DiagText(stage["methodology"])));
        }
    }

    private static async Task<int> DiagExportAsync(CliCommandContext ctx)
    {
        var lang = ctx.Language;
        var args = ctx.Args;
        var json = HasDiagFlag(args, "--json");
        var preview = HasDiagFlag(args, "--preview");
        var outPath = TryDiagOption(args, "--out", out var outRaw) ? outRaw : null;
        if (!TryReadOptionalPathOption(args, "--input", out var inputPath, out _))
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.inputMissingValue"));
            return 2;
        }

        if (preview && outPath is not null)
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.previewNoOut"));
            return 2;
        }

        if (!TryDiagBoundedInt(args, "--max-events", 0, RunDiagnosticsExporter.MaximumMaxEvents,
                RunDiagnosticsExporter.DefaultMaxEvents, lang, out var maxEvents) ||
            !TryDiagBoundedInt(args, "--max-runs", 1, RunDiagnosticsExporter.MaximumMaxRuns,
                RunDiagnosticsExporter.DefaultMaxRuns, lang, out var maxRuns) ||
            !TryDiagBoundedInt(args, "--max-bytes", RunDiagnosticsExporter.MinimumMaxBytes,
                RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultMaxBytes, lang,
                out var maxBytes) ||
            !TryDiagBoundedInt(args, "--timeout-ms", RunDiagnosticsExporter.MinimumTimeoutMs,
                RunDiagnosticsExporter.MaximumTimeoutMs, RunDiagnosticsExporter.DefaultTimeoutMs, lang,
                out var timeoutMs))
        {
            return 2;
        }

        var options = new RunDiagnosticsExportOptions
        {
            TableName = ctx.TableFilter,
            MaxRuns = maxRuns,
            MaxEvents = maxEvents,
            MaxBytes = maxBytes,
            TimeoutMs = timeoutMs
        };

        if (inputPath is not null)
        {
            var loaded = DiagnosticsReportFileStore.LoadAndValidateReport(inputPath, ctx.Config.ProjectName,
                ctx.TableFilter, maxBytes, timeoutMs, ctx.CancellationToken, maxRuns, maxEvents);
            if (!loaded.Succeeded)
            {
                return WriteInputFailure(lang, inputPath, loaded);
            }

            if (preview || outPath is null)
            {
                Console.WriteLine(loaded.Json);
                return 0;
            }

            var written = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(outPath,
                loaded.Utf8Bytes, ctx.CancellationToken);
            if (!written.Succeeded)
            {
                WriteOutputWriteFailure(lang, outPath, written);
                return 1;
            }

            if (json)
            {
                var ack = new
                {
                    ok = true,
                    file = Path.GetFullPath(outPath),
                    bytes = written.BytesWritten,
                    runs = loaded.IncludedRuns,
                    events = loaded.IncludedEvents,
                    truncated = loaded.Truncated,
                    truncatedRuns = loaded.TruncatedRuns,
                    truncatedEvents = loaded.TruncatedEvents,
                    truncatedBytes = loaded.TruncatedBytes,
                    source = "report_file",
                    schemaVersion = loaded.SchemaVersion
                };
                Console.WriteLine(JsonSerializer.Serialize(ack, s_diagJsonOptions));
                return 0;
            }

            Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.exported", Path.GetFullPath(outPath),
                written.BytesWritten, loaded.IncludedRuns, loaded.IncludedEvents));
            if (loaded.Truncated)
            {
                Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.outTruncatedFlags",
                    loaded.TruncatedRuns, loaded.TruncatedEvents, loaded.TruncatedBytes));
            }

            return 0;
        }

        var result = RunDiagnosticsExporter.Export(ctx.RunDiagnostics, ctx.Config.ProjectName, options,
            TimeProvider.System, ctx.CancellationToken);
        if (!result.Succeeded)
        {
            if (result.Status == RunDiagnosticsExportStatus.TimedOut)
            {
                Console.Error.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.timeout"));
            }
            else
            {
                Console.Error.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.exportFailed",
                    result.ErrorCode ?? "diagnostics_export_failed"));
            }

            return 1;
        }

        var outputJson = result.Json;
        var outputBytes = result.Utf8Bytes;
        try
        {
            if (JsonNode.Parse(result.Json) is JsonObject report)
            {
                // No --input: keep the process-memory scope explicit in both preview JSON and file.
                report["source"] = "process_memory";
                report["hint"] = Messages.Get(lang, "w3.diagnostics.cli.scopeHintText");
                if (DiagnosticsReportFileStore.TryFitReportToBytes(report, maxBytes, ctx.CancellationToken,
                        out var fittedJson, out var fittedBytes))
                {
                    outputJson = fittedJson;
                    outputBytes = fittedBytes;
                }
            }
        }
        catch (JsonException)
        {
            // The exporter always emits valid JSON; retain its already-redacted bytes if parsing fails.
        }

        if (preview || outPath is null)
        {
            Console.WriteLine(outputJson);
            return 0;
        }

        var memoryWritten = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(outPath,
            outputBytes, ctx.CancellationToken);
        if (!memoryWritten.Succeeded)
        {
            WriteOutputWriteFailure(lang, outPath, memoryWritten);
            return 1;
        }

        if (json)
        {
            var ack = new
            {
                ok = true,
                file = Path.GetFullPath(outPath),
                bytes = memoryWritten.BytesWritten,
                runs = result.IncludedRuns,
                events = result.IncludedEvents,
                truncated = result.Truncated,
                source = "process_memory",
                hint = Messages.Get(lang, "w3.diagnostics.cli.scopeHintText"),
                schemaVersion = result.SchemaVersion
            };
            Console.WriteLine(JsonSerializer.Serialize(ack, s_diagJsonOptions));
            return 0;
        }

        Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.exported", Path.GetFullPath(outPath),
            memoryWritten.BytesWritten, result.IncludedRuns, result.IncludedEvents));
        if (result.Truncated)
        {
            Console.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.truncated", result.TruncatedRuns,
                result.TruncatedEvents, result.TruncatedBytes));
        }

        Console.WriteLine(Messages.Get(lang, "w3.diagnostics.cli.scopeHintText"));
        return 0;
    }

    private static int WriteInputFailure(AppLanguage lang, string inputPath, DiagnosticsReportLoadResult loaded)
    {
        var code = loaded.ErrorCode ?? DiagnosticsReportFileStore.InputInvalidCode;
        var key = code switch
        {
            DiagnosticsReportFileStore.InputNotFoundCode => "w3.diagnostics.cli.inputErrorNotFound",
            DiagnosticsReportFileStore.InputUnreadableCode => "w3.diagnostics.cli.inputErrorUnreadable",
            DiagnosticsReportFileStore.InputTooLargeCode => "w3.diagnostics.cli.inputErrorTooLarge",
            DiagnosticsReportFileStore.InputVersionUnsupportedCode =>
                "w3.diagnostics.cli.inputErrorVersionUnsupported",
            DiagnosticsReportFileStore.ProjectMismatchCode => "w3.diagnostics.cli.inputErrorProjectMismatch",
            DiagnosticsReportFileStore.InputTimeoutCode => "w3.diagnostics.cli.inputErrorTimeout",
            DiagnosticsReportFileStore.ReportTooSmallCode => "w3.diagnostics.cli.inputErrorTooSmall",
            _ => "w3.diagnostics.cli.inputErrorInvalid"
        };
        Console.Error.WriteLine(Messages.Format(lang, key, inputPath));
        return loaded.Status == DiagnosticsReportLoadStatus.InvalidInput ? 2 : 1;
    }

    private static void WriteOutputWriteFailure(AppLanguage lang, string outPath,
        DiagnosticsReportWriteResult written)
    {
        if (written.ErrorCode == DiagnosticsReportFileStore.FileExistsCode)
        {
            Console.Error.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.outErrorFileExists", outPath));
            return;
        }

        Console.Error.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.outErrorWriteFailed", outPath,
            written.ErrorMessage ?? DiagnosticsReportFileStore.WriteFailedCode));
    }

    /// <summary>
    /// Saves the just-finished sync/inspection run after its normal summary, only when
    /// <c>--diagnostics-out</c> was explicitly provided. This method is deliberately advisory: it
    /// never returns or changes a primary exit code, and every warning goes to stderr and the file log.
    /// </summary>
    internal static async Task TryExportRunDiagnosticsReportAsync(
        AppLanguage lang,
        RollingFileLogger logger,
        IRunDiagnosticsCollector? collector,
        LetheWakeConfig config,
        string? tableFilter,
        string outputPath)
    {
        try
        {
            var result = RunDiagnosticsExporter.Export(collector, config.ProjectName,
                new RunDiagnosticsExportOptions { TableName = tableFilter }, TimeProvider.System,
                CancellationToken.None);
            if (!result.Succeeded)
            {
                Warn(logger, Messages.Format(lang, "w3.diagnostics.cli.warnExportFailed",
                    result.ErrorCode ?? "diagnostics_export_failed"));
                return;
            }

            var written = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(outputPath,
                result.Utf8Bytes, CancellationToken.None);
            if (written.Succeeded)
            {
                return;
            }

            if (written.ErrorCode == DiagnosticsReportFileStore.FileExistsCode)
            {
                Warn(logger, Messages.Format(lang, "w3.diagnostics.cli.warnFileExists", outputPath));
            }
            else
            {
                Warn(logger, Messages.Format(lang, "w3.diagnostics.cli.warnWriteFailed", outputPath,
                    written.ErrorMessage ?? DiagnosticsReportFileStore.WriteFailedCode));
            }
        }
        catch (Exception ex)
        {
            // Diagnostics must never mask the primary command exit code, including its own failures.
            Warn(logger, Messages.Format(lang, "w3.diagnostics.cli.warnExportFailed",
                ex.GetType().Name));
        }
    }

    private static void Warn(RollingFileLogger logger, string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch (Exception)
        {
            // Best-effort warning output.
        }

        try
        {
            logger.Error(message);
        }
        catch (Exception)
        {
            // A broken file logger must not change the primary command exit code either.
        }
    }

    internal static bool TryReadOptionalPathOption(string[] args, string name, out string? value, out bool invalid)
    {
        value = null;
        invalid = false;
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) ||
                args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                invalid = true;
                value = null;
                return false;
            }

            value ??= args[index + 1];
        }

        return true;
    }

    private static bool TryDiagBoundedInt(string[] args, string name, int minimum, int maximum, int fallback,
        AppLanguage lang, out int value)
    {
        value = fallback;
        if (!TryDiagOption(args, name, out var raw))
        {
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < minimum || parsed > maximum)
        {
            Console.Error.WriteLine(Messages.Format(lang, "w3.diagnostics.cli.numberInvalid", name, minimum, maximum));
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool HasDiagFlag(string[] args, string name) =>
        args.Any(argument => argument.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool TryDiagOption(string[] args, string name, out string value)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = args[index + 1];
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string DiagText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    private static double DiagDouble(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return double.NaN;
        }

        if (value.TryGetValue<double>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        if (value.TryGetValue<long>(out var longNumber))
        {
            return longNumber;
        }

        return double.NaN;
    }

    private static string DiagNumber(JsonNode? node, string format) =>
        DiagDouble(node) is var number && double.IsFinite(number)
            ? number.ToString(format, CultureInfo.InvariantCulture)
            : "—";

    private static string DiagInteger(JsonNode? node) =>
        DiagDouble(node) is var number && double.IsFinite(number)
            ? ((long)Math.Round(number)).ToString(CultureInfo.InvariantCulture)
            : "0";

    private static string StageLabel(AppLanguage lang, string stage)
    {
        var key = stage switch
        {
            "Read" => "read",
            "Encode" => "encode",
            "Compress" => "compress",
            "Upload" => "upload",
            "Confirm" => "confirm",
            "QueryState" => "query_state",
            "Persist" => "persist",
            _ => stage.ToLowerInvariant()
        };
        return Messages.Get(lang, "w3.diagnostics.stage." + key);
    }
}
