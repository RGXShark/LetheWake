using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Host.Cli;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3 Fix01-02 offline tests: atomic no-overwrite report writes, untrusted report validation and
/// re-redaction, bounded filtering/trimming, zero-write preview, process-memory scope disclosure
/// and Chinese/space-containing paths. All fixtures are synthetic; no database is needed.
/// </summary>
[Collection("Isolated credential home")]
public sealed class W3Fix0102CliDiagnosticsTests
{
    private static readonly DateTimeOffset s_baseTime = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
    private const string ProjectA = "project-a";
    private const string ErrorSummary = "code=load_put_timeout; state=UNKNOWN; http=504";
    private const string ErrorCode = "load_put_timeout";
    private static readonly SemaphoreSlim s_consoleGate = new(1, 1);

    [Fact]
    public async Task AtomicNoOverwrite_FirstWriteSucceeds_ThenRejectsExistingFileWithoutChangingIt()
    {
        using var temp = new TempWorkspace();
        var directory = Path.Combine(temp.Root, "中文 报告 目录");
        var target = Path.Combine(directory, "订单 诊断.json");
        var firstBytes = Encoding.UTF8.GetBytes("{\"run\":\"第一版\"}");

        var first = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(target, firstBytes,
            CancellationToken.None);

        Assert.True(first.Succeeded);
        Assert.Null(first.ErrorCode);
        Assert.Equal(Path.GetFullPath(target), first.FullPath);
        Assert.Equal(firstBytes.Length, first.BytesWritten);
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        var original = await File.ReadAllBytesAsync(target);
        var second = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(target,
            Encoding.UTF8.GetBytes("{\"run\":\"第二版不能覆盖\"}"), CancellationToken.None);

        Assert.False(second.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.FileExistsCode, second.ErrorCode);
        Assert.Equal(original, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public async Task UnwritableTarget_ReturnsWriteFailed_CleansTempAndDoesNotMaskPrimaryExit()
    {
        using var temp = new TempWorkspace();
        var directory = Path.Combine(temp.Root, "不可写 报告 目录");
        Directory.CreateDirectory(directory);
        var deny = DirectoryWriteDeny.TryApply(directory);

        string target;
        if (deny is not null)
        {
            target = Path.Combine(directory, "不能写入 报告.json");
        }
        else
        {
            // Deterministic fallback when the host cannot apply a deny ACL (for example root on Unix).
            var blocker = Path.Combine(temp.Root, "不是目录.txt");
            await File.WriteAllTextAsync(blocker, "not a directory");
            target = Path.Combine(blocker, "报告.json");
        }

        try
        {
            var direct = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(target,
                Encoding.UTF8.GetBytes("{\"run\":\"写入失败\"}"), CancellationToken.None);
            Assert.False(direct.Succeeded);
            Assert.Equal(DiagnosticsReportFileStore.WriteFailedCode, direct.ErrorCode);
            Assert.False(File.Exists(target));

            var collector = CreateCollector(Summary("write-fail-run", ProjectA, "orders"));
            var config = new LetheWakeConfig
            {
                ProjectName = ProjectA,
                Logging = new LoggingConfig { LogDirectory = Path.Combine(temp.Root, "日志 目录") }
            };
            var logger = new RollingFileLogger(config.Logging);
            var (_, error) = await CaptureConsoleAsync(async () =>
            {
                var primaryExit = await SimulatePrimaryFailureAsync(collector, config, target, logger);
                // The advisory exporter must not return or mutate the primary command outcome.
                Assert.Equal(1, primaryExit);
            });

            Assert.Contains("diagnostics_write_failed", error, StringComparison.Ordinal);
            Assert.NotNull(logger.ActiveLogFilePath);
            Assert.True(File.Exists(logger.ActiveLogFilePath!));
            Assert.Contains("diagnostics_write_failed", await File.ReadAllTextAsync(logger.ActiveLogFilePath!),
                StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }
        finally
        {
            // Restore the ACL before enumerating the previously denied directory for leftover temp files.
            deny?.Dispose();
        }

        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task LoadAndValidateReport_RejectsUntrustedInput_WithExit2AndMachineCodes()
    {
        using var temp = new TempWorkspace();
        var collector = CreateCollector(Summary("validation-run", ProjectA, "orders"));
        var exported = ExportReport(collector, ProjectA);
        Assert.True(exported.Succeeded, exported.ErrorCode);
        var validPath = Path.Combine(temp.Root, "有效 报告.json");
        await File.WriteAllBytesAsync(validPath, exported.Utf8Bytes);

        var positive = DiagnosticsReportFileStore.LoadAndValidateReport(validPath, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.True(positive.Succeeded, positive.ErrorCode);
        Assert.Equal("report_file", positive.Report!["source"]!.GetValue<string>());

        var missingPath = Path.Combine(temp.Root, "不存在 报告.json");
        var missing = DiagnosticsReportFileStore.LoadAndValidateReport(missingPath, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.False(missing.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputNotFoundCode, missing.ErrorCode);
        await AssertSummaryRejectedAsync(missingPath, DiagnosticsReportFileStore.InputNotFoundCode);

        var unreadable = DiagnosticsReportFileStore.LoadAndValidateReport(temp.Root, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.False(unreadable.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputUnreadableCode, unreadable.ErrorCode);
        await AssertSummaryRejectedAsync(temp.Root, DiagnosticsReportFileStore.InputUnreadableCode);

        var invalidPath = Path.Combine(temp.Root, "损坏 报告.json");
        await File.WriteAllTextAsync(invalidPath, "{ this is not json", new UTF8Encoding(false));
        var invalid = DiagnosticsReportFileStore.LoadAndValidateReport(invalidPath, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.False(invalid.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputInvalidCode, invalid.ErrorCode);
        await AssertSummaryRejectedAsync(invalidPath, DiagnosticsReportFileStore.InputInvalidCode);

        var versionPath = Path.Combine(temp.Root, "版本 不符.json");
        var versionNode = ParseObject(exported.Json);
        versionNode["schemaVersion"] = 2;
        await File.WriteAllTextAsync(versionPath, versionNode.ToJsonString(), new UTF8Encoding(false));
        var version = DiagnosticsReportFileStore.LoadAndValidateReport(versionPath, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.False(version.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputVersionUnsupportedCode, version.ErrorCode);
        await AssertSummaryRejectedAsync(versionPath, DiagnosticsReportFileStore.InputVersionUnsupportedCode);

        var oversizedPath = Path.Combine(temp.Root, "超大 报告.json");
        await File.WriteAllBytesAsync(oversizedPath, new byte[2048]);
        var oversized = DiagnosticsReportFileStore.LoadAndValidateReport(oversizedPath, ProjectA, null,
            1024, RunDiagnosticsExporter.DefaultTimeoutMs, CancellationToken.None);
        Assert.False(oversized.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputTooLargeCode, oversized.ErrorCode);
        await AssertSummaryRejectedAsync(oversizedPath, DiagnosticsReportFileStore.InputTooLargeCode,
            "--max-bytes", "1024");

        var mismatchPath = Path.Combine(temp.Root, "其他 项目.json");
        var mismatchNode = ParseObject(exported.Json);
        mismatchNode["projectName"] = "other-project";
        await File.WriteAllTextAsync(mismatchPath, mismatchNode.ToJsonString(), new UTF8Encoding(false));
        var mismatch = DiagnosticsReportFileStore.LoadAndValidateReport(mismatchPath, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.ProjectMismatchCode, mismatch.ErrorCode);
        var mismatchCli = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--input", mismatchPath], ProjectA, null);
        Assert.Equal(2, mismatchCli.Exit);
        Assert.Contains(DiagnosticsReportFileStore.ProjectMismatchCode, mismatchCli.Error,
            StringComparison.Ordinal);
        Assert.Equal(string.Empty, mismatchCli.Output);
        Assert.DoesNotContain("other-project", mismatchCli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InputSummary_ReportsPreciseRunDetails_AndCaseInsensitiveTableFilterWithLimit()
    {
        using var temp = new TempWorkspace();
        var newerFailure = Summary("orders-new", ProjectA, "Orders", succeeded: false,
            firstErrorCode: ErrorCode, firstErrorSummary: ErrorSummary, started: s_baseTime.AddMinutes(3),
            rowsRead: 7, rowsLoaded: 6);
        var olderSuccess = Summary("orders-old", ProjectA, "orders", succeeded: true,
            started: s_baseTime.AddMinutes(1), rowsRead: 5, rowsLoaded: 5);
        var otherTable = Summary("customers-1", ProjectA, "customers", succeeded: true,
            started: s_baseTime.AddMinutes(2), rowsRead: 4, rowsLoaded: 4);
        var collector = CreateCollector(olderSuccess, newerFailure, otherTable);
        var exported = ExportReport(collector, ProjectA);
        Assert.True(exported.Succeeded, exported.ErrorCode);
        var reportPath = Path.Combine(temp.Root, "报告 目录", "订单 诊断.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        await File.WriteAllBytesAsync(reportPath, exported.Utf8Bytes);

        var cli = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--input", reportPath, "--table", "oRdErS", "--json"],
            ProjectA, "oRdErS");
        Assert.Equal(0, cli.Exit);
        Assert.Equal(string.Empty, cli.Error);
        var doc = ParseObject(cli.Output);
        Assert.Equal("report_file", doc["source"]!.GetValue<string>());
        Assert.Equal(RunDiagnosticsCollector.RetentionScope, doc["retentionScope"]!.GetValue<string>());
        Assert.Equal(2, doc["totalRuns"]!.GetValue<int>());
        Assert.Equal(2, doc["includedRuns"]!.GetValue<int>());
        Assert.False(doc["truncated"]!.GetValue<bool>());
        var runs = Assert.IsType<JsonArray>(doc["runs"]);
        Assert.Equal(2, runs.Count);
        Assert.DoesNotContain("customers-1", cli.Output, StringComparison.Ordinal);

        var newest = runs.OfType<JsonObject>().Single(run =>
            run["runId"]!.GetValue<string>() == "orders-new");
        Assert.Equal("Orders", newest["tableName"]!.GetValue<string>());
        Assert.Equal(ErrorCode, newest["firstErrorCode"]!.GetValue<string>());
        Assert.Equal(ErrorSummary, newest["firstErrorSummary"]!.GetValue<string>());
        Assert.Equal(7L, newest["rowsRead"]!.GetValue<long>());
        Assert.Equal(6L, newest["rowsLoaded"]!.GetValue<long>());
        Assert.Equal(0, newest["events"]!.AsArray().Count);
        var stages = Assert.IsType<JsonArray>(newest["stageSummaries"]);
        Assert.NotEmpty(stages);
        Assert.Contains(stages, stage => stage is JsonObject item &&
                                         item["stage"]?.GetValue<string>() == "Read" &&
                                         item["collected"] is not null);

        var limited = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--input", reportPath, "--table", "oRdErS", "--limit", "1", "--json"],
            ProjectA, "oRdErS");
        Assert.Equal(0, limited.Exit);
        var limitedDoc = ParseObject(limited.Output);
        Assert.Equal(2, limitedDoc["totalRuns"]!.GetValue<int>());
        Assert.Equal(1, limitedDoc["includedRuns"]!.GetValue<int>());
        Assert.True(limitedDoc["truncated"]!.GetValue<bool>());
        var limitedRuns = Assert.IsType<JsonArray>(limitedDoc["runs"]);
        Assert.Equal(1, limitedRuns.Count);
        Assert.Equal("orders-new", limitedRuns[0]!["runId"]!.GetValue<string>());

        var textCli = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--input", reportPath, "--table", "oRdErS"], ProjectA, "oRdErS");
        Assert.Equal(0, textCli.Exit);
        Assert.Equal(string.Empty, textCli.Error);
        Assert.Contains("report_file", textCli.Output, StringComparison.Ordinal);
        Assert.Contains("orders-new", textCli.Output, StringComparison.Ordinal);
        Assert.Contains(ErrorSummary, textCli.Output, StringComparison.Ordinal);
        Assert.Contains("7", textCli.Output, StringComparison.Ordinal);
        Assert.Contains("6", textCli.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("customers-1", textCli.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InputExportPreview_IsReRedacted_AndWritesNothingToDisk()
    {
        using var temp = new TempWorkspace();
        var collector = CreateCollector(Summary("preview-run", ProjectA, "orders",
            rowsRead: 5, rowsLoaded: 5));
        var exported = ExportReport(collector, ProjectA);
        Assert.True(exported.Succeeded, exported.ErrorCode);
        var root = ParseObject(exported.Json);
        var run = root["runs"]!.AsArray()[0]!.AsObject();
        run["firstErrorSummary"] = "password=SENTINEL77; Authorization: Bearer SENTINEL88";
        run["rawBody"] = "SENTINEL99";
        run["password"] = "SENTINEL100";
        root["apiKey"] = "SENTINEL102";
        if (root["metrics"] is JsonObject metrics)
        {
            metrics["connectionString"] = "SENTINEL103";
        }

        var inputDirectory = Path.Combine(temp.Root, "只读 输入 目录");
        Directory.CreateDirectory(inputDirectory);
        var inputPath = Path.Combine(inputDirectory, "被篡改 报告.json");
        await File.WriteAllTextAsync(inputPath, root.ToJsonString(), new UTF8Encoding(false));
        var beforeEntries = Directory.GetFileSystemEntries(inputDirectory)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var beforeBytes = await File.ReadAllBytesAsync(inputPath);

        var cli = await RunDiagnosticsCliAsync(
            ["diagnostics", "export", "--input", inputPath, "--preview", "--json"], ProjectA, null);

        Assert.Equal(0, cli.Exit);
        Assert.Equal(string.Empty, cli.Error);
        foreach (var sentinel in new[]
                 {
                     "SENTINEL77", "SENTINEL88", "SENTINEL99", "SENTINEL100", "SENTINEL102", "SENTINEL103"
                 })
        {
            Assert.DoesNotContain(sentinel, cli.Output, StringComparison.Ordinal);
        }

        Assert.Contains("[redacted", cli.Output, StringComparison.Ordinal);
        var report = ParseObject(cli.Output);
        Assert.Equal("report_file", report["source"]!.GetValue<string>());
        Assert.Equal(1, report["counts"]!["includedRuns"]!.GetValue<int>());
        Assert.DoesNotContain("SENTINEL77", report["runs"]!.AsArray()[0]!.ToJsonString(),
            StringComparison.Ordinal);
        var afterEntries = Directory.GetFileSystemEntries(inputDirectory)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        Assert.Equal(beforeEntries, afterEntries);
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(inputPath));
    }

    [Fact]
    public async Task InputExportOut_IsAtomicNoOverwrite_AndPreservesExistingTarget()
    {
        using var temp = new TempWorkspace();
        var collector = CreateCollector(Summary("out-run", ProjectA, "orders",
            rowsRead: 5, rowsLoaded: 5));
        var exported = ExportReport(collector, ProjectA);
        Assert.True(exported.Succeeded, exported.ErrorCode);
        var inputPath = Path.Combine(temp.Root, "输入 目录", "来源 报告.json");
        Directory.CreateDirectory(Path.GetDirectoryName(inputPath)!);
        await File.WriteAllBytesAsync(inputPath, exported.Utf8Bytes);

        var outputDirectory = Path.Combine(temp.Root, "导出 目录");
        Directory.CreateDirectory(outputDirectory);
        var target = Path.Combine(outputDirectory, "新 报告.json");
        var writtenCli = await RunDiagnosticsCliAsync(
            ["diagnostics", "export", "--input", inputPath, "--out", target, "--json"], ProjectA, null);

        Assert.Equal(0, writtenCli.Exit);
        Assert.Equal(string.Empty, writtenCli.Error);
        Assert.True(File.Exists(target));
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.tmp"));
        var saved = ParseObject(await File.ReadAllTextAsync(target));
        Assert.Equal("report_file", saved["source"]!.GetValue<string>());
        var ack = ParseObject(writtenCli.Output);
        Assert.True(ack["ok"]!.GetValue<bool>());
        Assert.Equal("report_file", ack["source"]!.GetValue<string>());
        Assert.Equal(1, ack["runs"]!.GetValue<int>());

        var existingBytes = await File.ReadAllBytesAsync(target);
        var second = await RunDiagnosticsCliAsync(
            ["diagnostics", "export", "--input", inputPath, "--out", target, "--json"], ProjectA, null);
        Assert.Equal(1, second.Exit);
        Assert.Contains(DiagnosticsReportFileStore.FileExistsCode, second.Error, StringComparison.Ordinal);
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.tmp"));

        var directoryTarget = await RunDiagnosticsCliAsync(
            ["diagnostics", "export", "--input", inputPath, "--out", outputDirectory, "--json"],
            ProjectA, null);
        Assert.Equal(1, directoryTarget.Exit);
        Assert.Contains(DiagnosticsReportFileStore.WriteFailedCode, directoryTarget.Error,
            StringComparison.Ordinal);
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.tmp"));
    }

    [Fact]
    public async Task WithoutInput_SourceIsProcessMemory_WithLocalizedHint_AndTextScopeDisclosure()
    {
        var emptyCollector = new RunDiagnosticsCollector();
        var summaryJson = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--json"], ProjectA, null, emptyCollector);
        Assert.Equal(0, summaryJson.Exit);
        Assert.Equal(string.Empty, summaryJson.Error);
        var summaryDoc = ParseObject(summaryJson.Output);
        Assert.Equal("process_memory", summaryDoc["source"]!.GetValue<string>());
        Assert.Equal(RunDiagnosticsCollector.RetentionScope, summaryDoc["retentionScope"]!.GetValue<string>());
        var hint = summaryDoc["hint"]!.GetValue<string>();
        Assert.Contains("--diagnostics-out", hint, StringComparison.Ordinal);
        Assert.Contains("--input", hint, StringComparison.Ordinal);
        Assert.Equal(0, summaryDoc["totalRuns"]!.GetValue<int>());
        Assert.Empty(Assert.IsType<JsonArray>(summaryDoc["runs"]));

        var summaryText = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary"], ProjectA, null, emptyCollector);
        Assert.Equal(0, summaryText.Exit);
        Assert.Contains("process memory", summaryText.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--diagnostics-out", summaryText.Output, StringComparison.Ordinal);
        Assert.Contains("--input", summaryText.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("report_file", summaryText.Output, StringComparison.Ordinal);

        var preview = await RunDiagnosticsCliAsync(
            ["diagnostics", "export", "--preview", "--json"], ProjectA, null, emptyCollector);
        Assert.Equal(0, preview.Exit);
        Assert.Equal(string.Empty, preview.Error);
        var previewDoc = ParseObject(preview.Output);
        Assert.Equal("process_memory", previewDoc["source"]!.GetValue<string>());
        Assert.Equal(RunDiagnosticsCollector.RetentionScope, previewDoc["retentionScope"]!.GetValue<string>());
        Assert.Contains("--diagnostics-out", previewDoc["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(0, previewDoc["counts"]!["matchingRuns"]!.GetValue<int>());

        var memoryCollector = CreateCollector(Summary("memory-run", ProjectA, "orders",
            rowsRead: 5, rowsLoaded: 5));
        var memoryJson = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--json"], ProjectA, null, memoryCollector);
        Assert.Equal(0, memoryJson.Exit);
        var memoryDoc = ParseObject(memoryJson.Output);
        Assert.Equal("process_memory", memoryDoc["source"]!.GetValue<string>());
        Assert.Equal(1, memoryDoc["totalRuns"]!.GetValue<int>());
        Assert.Contains(memoryDoc["runs"]!.AsArray(),
            run => run is JsonObject item && item["runId"]?.GetValue<string>() == "memory-run");
    }

    [Fact]
    public async Task SyncTailWriter_WithChineseSpacePath_ProducesReportReadableByIndependentSummary()
    {
        using var temp = new TempWorkspace();
        var collector = CreateCollector(
            Summary("success-1", ProjectA, "orders", succeeded: true, started: s_baseTime,
                rowsRead: 5, rowsLoaded: 5),
            Summary("failed-1", ProjectA, "orders", succeeded: false, firstErrorCode: ErrorCode,
                firstErrorSummary: ErrorSummary, started: s_baseTime.AddSeconds(1), rowsRead: 2,
                rowsLoaded: 0));
        var config = new LetheWakeConfig
        {
            ProjectName = ProjectA,
            Logging = new LoggingConfig { LogDirectory = Path.Combine(temp.Root, "日志 目录") }
        };
        var logger = new RollingFileLogger(config.Logging);
        var outputPath = Path.Combine(temp.Root, "报告 目录", "同步 诊断.json");

        var (stdout, stderr) = await CaptureConsoleAsync(async () =>
            await Program.TryExportRunDiagnosticsReportAsync(AppLanguage.EnUs, logger, collector, config,
                null, outputPath));

        Assert.Equal(string.Empty, stdout);
        Assert.Equal(string.Empty, stderr);
        Assert.True(File.Exists(outputPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(outputPath)!, "*.tmp"));

        var loaded = DiagnosticsReportFileStore.LoadAndValidateReport(outputPath, ProjectA, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.True(loaded.Succeeded, loaded.ErrorCode);
        Assert.Equal(2, loaded.MatchingRuns);
        Assert.Equal(2, loaded.IncludedRuns);
        var failed = loaded.Report!["runs"]!.AsArray().OfType<JsonObject>().Single(run =>
            run["runId"]!.GetValue<string>() == "failed-1");
        Assert.False(failed["succeeded"]!.GetValue<bool>());
        Assert.Equal(ErrorCode, failed["firstErrorCode"]!.GetValue<string>());
        Assert.Equal(ErrorSummary, failed["firstErrorSummary"]!.GetValue<string>());

        var summary = await RunDiagnosticsCliAsync(
            ["diagnostics", "summary", "--input", outputPath, "--table", "orders", "--json"],
            ProjectA, "orders");
        Assert.Equal(0, summary.Exit);
        Assert.Equal(string.Empty, summary.Error);
        var doc = ParseObject(summary.Output);
        Assert.Equal("report_file", doc["source"]!.GetValue<string>());
        Assert.Equal(2, doc["totalRuns"]!.GetValue<int>());
        var runs = Assert.IsType<JsonArray>(doc["runs"]);
        Assert.Equal(2, runs.Count);
        Assert.Contains(runs, run => run is JsonObject item &&
                                     item["runId"]?.GetValue<string>() == "failed-1" &&
                                     item["firstErrorSummary"]?.GetValue<string>() == ErrorSummary);

        var crossProject = DiagnosticsReportFileStore.LoadAndValidateReport(outputPath, "project-b", null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs,
            CancellationToken.None);
        Assert.False(crossProject.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.ProjectMismatchCode, crossProject.ErrorCode);
    }

    [Fact]
    public async Task InputExport_TrimsRunsAndEvents_AndRecalculatesAccountingAndByteBound()
    {
        using var temp = new TempWorkspace();
        var first = Summary("trim-a", ProjectA, "orders", succeeded: false, firstErrorCode: ErrorCode,
            firstErrorSummary: ErrorSummary, started: s_baseTime, rowsRead: 3, rowsLoaded: 2,
            events: MakeEvents("trim-a", s_baseTime, 3));
        var second = Summary("trim-b", ProjectA, "orders", succeeded: false, firstErrorCode: ErrorCode,
            firstErrorSummary: ErrorSummary, started: s_baseTime.AddSeconds(2), rowsRead: 4, rowsLoaded: 3,
            events: MakeEvents("trim-b", s_baseTime.AddSeconds(2), 3));
        var collector = CreateCollector(first, second);
        var exported = ExportReport(collector, ProjectA);
        Assert.True(exported.Succeeded, exported.ErrorCode);
        var reportPath = Path.Combine(temp.Root, "裁剪 报告.json");
        await File.WriteAllBytesAsync(reportPath, exported.Utf8Bytes);

        var trimmed = await RunDiagnosticsCliAsync(
            ["diagnostics", "export", "--input", reportPath, "--preview", "--max-runs", "1",
                "--max-events", "1"], ProjectA, null);

        Assert.Equal(0, trimmed.Exit);
        Assert.Equal(string.Empty, trimmed.Error);
        var doc = ParseObject(trimmed.Output);
        Assert.Equal("report_file", doc["source"]!.GetValue<string>());
        Assert.Equal(1, doc["counts"]!["includedRuns"]!.GetValue<int>());
        Assert.Equal(1, doc["counts"]!["includedEvents"]!.GetValue<int>());
        Assert.Equal(2, doc["counts"]!["matchingRuns"]!.GetValue<int>());
        Assert.True(doc["truncated"]!["runs"]!.GetValue<bool>());
        Assert.True(doc["truncated"]!["events"]!.GetValue<bool>());
        Assert.True(doc["truncated"]!["any"]!.GetValue<bool>());
        var runs = Assert.IsType<JsonArray>(doc["runs"]);
        Assert.Equal(1, runs.Count);
        Assert.Equal("trim-b", runs[0]!["runId"]!.GetValue<string>());
        var events = Assert.IsType<JsonArray>(runs[0]!["events"]);
        Assert.Equal(1, events.Count);
        Assert.Equal("trim-b-e0", events[0]!["eventId"]!.GetValue<string>());

        var fileLength = new FileInfo(reportPath).Length;
        var tight = DiagnosticsReportFileStore.LoadAndValidateReport(reportPath, ProjectA, null,
            (int)fileLength, RunDiagnosticsExporter.DefaultTimeoutMs, CancellationToken.None);
        Assert.True(tight.Succeeded, tight.ErrorCode);
        Assert.True(tight.Utf8Bytes.Length <= fileLength);
        Assert.Equal(tight.Utf8Bytes.Length, Encoding.UTF8.GetByteCount(tight.Json));
    }

    [Fact]
    public void PathOptions_RequireNonEmptyValuesNotStartingWithDoubleDash()
    {
        Assert.False(Program.TryReadOptionalPathOption(
            ["sync-full", "--diagnostics-out"], "--diagnostics-out", out _, out var missingInvalid));
        Assert.True(missingInvalid);

        Assert.False(Program.TryReadOptionalPathOption(
            ["sync-full", "--diagnostics-out", "   "], "--diagnostics-out", out _, out var blankInvalid));
        Assert.True(blankInvalid);

        Assert.False(Program.TryReadOptionalPathOption(
            ["diagnostics", "summary", "--input", "--json"], "--input", out _, out var optionInvalid));
        Assert.True(optionInvalid);

        Assert.True(Program.TryReadOptionalPathOption(
            ["sync-full", "--diagnostics-out", "报告 目录/运行 诊断.json"], "--diagnostics-out",
            out var path, out var valid));
        Assert.False(valid);
        Assert.Equal("报告 目录/运行 诊断.json", path);

        Assert.True(Program.TryReadOptionalPathOption(
            ["diagnostics", "summary"], "--input", out var absent, out var absentInvalid));
        Assert.False(absentInvalid);
        Assert.Null(absent);
    }

    [Fact]
    public void W3Fix0102Keys_HaveBilingualParity_AndMachineCodes()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        var prefixes = new[]
        {
            "w3.diagnostics.cli.input", "w3.diagnostics.cli.out",
            "w3.diagnostics.cli.scopeHint", "w3.diagnostics.cli.warn"
        };
        var keys = zh.Keys.Where(key => prefixes.Any(prefix =>
                           key.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.True(en.ContainsKey(key), $"Missing en-US key '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(zh[key]), $"Empty zh-CN value for '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"Empty en-US value for '{key}'");
        }

        Assert.Contains(DiagnosticsReportFileStore.InputInvalidCode,
            zh["w3.diagnostics.cli.inputErrorInvalid"], StringComparison.Ordinal);
        Assert.Contains(DiagnosticsReportFileStore.ProjectMismatchCode,
            en["w3.diagnostics.cli.inputErrorProjectMismatch"], StringComparison.Ordinal);
        Assert.Contains(DiagnosticsReportFileStore.FileExistsCode,
            zh["w3.diagnostics.cli.outErrorFileExists"], StringComparison.Ordinal);
        Assert.Contains(DiagnosticsReportFileStore.WriteFailedCode,
            en["w3.diagnostics.cli.warnWriteFailed"], StringComparison.Ordinal);
        Assert.Contains("--diagnostics-out", zh["w3.diagnostics.cli.scopeHintText"], StringComparison.Ordinal);
        Assert.Contains("--input", en["w3.diagnostics.cli.scopeHintText"], StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------
    // Harness helpers and synthetic doubles.
    // ---------------------------------------------------------------------------------------------

    private static async Task<int> SimulatePrimaryFailureAsync(IRunDiagnosticsCollector collector,
        LetheWakeConfig config, string target, RollingFileLogger logger)
    {
        const int primaryExit = 1;
        await Program.TryExportRunDiagnosticsReportAsync(AppLanguage.EnUs, logger, collector, config, null,
            target);
        return primaryExit;
    }

    private static RunDiagnosticSummary Summary(
        string runId,
        string project,
        string table,
        bool succeeded = true,
        string? firstErrorCode = null,
        string? firstErrorSummary = null,
        DateTimeOffset? started = null,
        long rowsRead = 0,
        long rowsLoaded = 0,
        IReadOnlyList<DiagnosticEvent>? events = null)
    {
        var start = started ?? s_baseTime;
        return new RunDiagnosticSummary
        {
            RunId = runId,
            ProjectName = project,
            TableName = table,
            PipelineId = table,
            Mode = SyncMode.Full,
            StartedAtUtc = start,
            FinishedAtUtc = start.AddMilliseconds(500),
            Succeeded = succeeded,
            FirstErrorCode = firstErrorCode,
            FirstErrorCategory = succeeded ? null : DiagnosticErrorCategory.Timeout,
            FirstErrorSummary = firstErrorSummary,
            FirstErrorAtUtc = succeeded ? null : start.AddMilliseconds(50),
            BatchesAttempted = 1,
            BatchesVerified = succeeded ? 1 : 0,
            RowsRead = rowsRead,
            RowsLoaded = rowsLoaded,
            Events = events ?? []
        };
    }

    private static List<DiagnosticEvent> MakeEvents(string runId, DateTimeOffset started, int count)
    {
        var events = new List<DiagnosticEvent>(count);
        for (var index = 0; index < count; index++)
        {
            var isFirst = index == 0;
            events.Add(new DiagnosticEvent
            {
                EventId = $"{runId}-e{index}",
                OccurredAtUtc = started.AddMilliseconds(100 + index),
                Stage = DiagnosticStage.Response,
                ErrorCategory = isFirst ? DiagnosticErrorCategory.Timeout : DiagnosticErrorCategory.None,
                ErrorCode = isFirst ? ErrorCode : null,
                Summary = isFirst ? ErrorSummary : "state=UNKNOWN",
                Label = "batch-1",
                Attempt = 1,
                RemoteState = isFirst ? "UNKNOWN" : "success"
            });
        }

        return events;
    }

    private static RunDiagnosticsCollector CreateCollector(params RunDiagnosticSummary[] summaries)
    {
        var collector = new RunDiagnosticsCollector();
        foreach (var summary in summaries)
        {
            collector.BeginRun(summary);
            foreach (var item in summary.Events)
            {
                collector.RecordEvent(summary.RunId, item);
            }

            collector.CompleteRun(summary);
        }

        return collector;
    }

    private static RunDiagnosticsExportResult ExportReport(IRunDiagnosticsCollector collector,
        string projectName) =>
        RunDiagnosticsExporter.Export(collector, projectName, new RunDiagnosticsExportOptions(),
            TimeProvider.System, CancellationToken.None);

    private static async Task AssertSummaryRejectedAsync(string inputPath, string code, params string[] extra)
    {
        var args = new List<string> { "diagnostics", "summary", "--input", inputPath };
        args.AddRange(extra);
        var cli = await RunDiagnosticsCliAsync(args.ToArray(), ProjectA, null);
        Assert.Equal(2, cli.Exit);
        Assert.Contains(code, cli.Error, StringComparison.Ordinal);
        Assert.Equal(string.Empty, cli.Output);
    }

    private static CliCommandContext DiagContext(string[] args, string projectName, string? tableFilter,
        IRunDiagnosticsCollector? collector, CancellationToken ct)
    {
        var config = new LetheWakeConfig { ProjectName = projectName };
        return new CliCommandContext(
            args,
            "diagnostics",
            "config.json",
            AppLanguage.EnUs,
            new HostConfiguration(config),
            config,
            null!,
            null!,
            null!,
            Array.Empty<TableSyncConfig>(),
            tableFilter,
            new RollingFileLogger(new LoggingConfig()),
            ct,
            collector);
    }

    private static async Task<CliResult> RunDiagnosticsCliAsync(string[] args, string projectName,
        string? tableFilter, IRunDiagnosticsCollector? collector = null, CancellationToken ct = default)
    {
        var context = DiagContext(args, projectName, tableFilter, collector, ct);
        var exit = 0;
        var (output, error) = await CaptureConsoleAsync(async () =>
        {
            var task = Program.DispatchW3(context);
            Assert.NotNull(task);
            exit = await task!;
        });
        return new CliResult(exit, output, error);
    }

    private static async Task<(string Output, string Error)> CaptureConsoleAsync(Func<Task> action)
    {
        await s_consoleGate.WaitAsync();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            await action();
            return (output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            s_consoleGate.Release();
        }
    }

    private static JsonObject ParseObject(string text) => Assert.IsType<JsonObject>(JsonNode.Parse(text));

    private readonly record struct CliResult(int Exit, string Output, string Error);

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "lethewake-w3f0102-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (Exception)
            {
                // Best-effort test cleanup; the unique temp root is never part of the repository.
            }
        }
    }

    /// <summary>
    /// Denies write access to one temporary directory for the current process user, then restores it.
    /// A deterministic blocker-file target is used by the test when the host grants the process
    /// enough privilege that the deny rule does not prevent writes (for example root on Unix).
    /// </summary>
    private sealed class DirectoryWriteDeny : IDisposable
    {
        private readonly string _directory;
        private readonly string? _windowsUser;
        private readonly UnixFileMode? _unixMode;
        private bool _disposed;

        private DirectoryWriteDeny(string directory, string? windowsUser, UnixFileMode? unixMode)
        {
            _directory = directory;
            _windowsUser = windowsUser;
            _unixMode = unixMode;
        }

        public static DirectoryWriteDeny? TryApply(string directory)
        {
            if (OperatingSystem.IsWindows())
            {
                var user = string.IsNullOrWhiteSpace(Environment.UserDomainName)
                    ? Environment.UserName
                    : Environment.UserDomainName + "\\" + Environment.UserName;
                if (!RunICacls(directory, "/deny", user + ":(OI)(CI)(W)"))
                {
                    return null;
                }

                var denied = new DirectoryWriteDeny(directory, user, null);
                if (!denied.ProbeWritable())
                {
                    return denied;
                }

                denied.Dispose();
                return null;
            }

            try
            {
                var original = File.GetUnixFileMode(directory);
                File.SetUnixFileMode(directory,
                    original & ~(UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
                var denied = new DirectoryWriteDeny(directory, null, original);
                if (!denied.ProbeWritable())
                {
                    return denied;
                }

                denied.Dispose();
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (OperatingSystem.IsWindows() && _windowsUser is not null)
            {
                RunICacls(_directory, "/remove:d", _windowsUser);
            }
            else if (_unixMode is not null)
            {
                try
                {
                    File.SetUnixFileMode(_directory, _unixMode.Value);
                }
                catch (Exception)
                {
                    // Best-effort test ACL/mode restoration.
                }
            }
        }

        private bool ProbeWritable()
        {
            try
            {
                var probe = Path.Combine(_directory, "probe.tmp");
                File.WriteAllBytes(probe, [1]);
                File.Delete(probe);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static bool RunICacls(params string[] arguments)
        {
            try
            {
                var startInfo = new ProcessStartInfo("icacls")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                foreach (var argument in arguments)
                {
                    startInfo.ArgumentList.Add(argument);
                }

                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    return false;
                }

                _ = process.StandardOutput.ReadToEnd();
                _ = process.StandardError.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
