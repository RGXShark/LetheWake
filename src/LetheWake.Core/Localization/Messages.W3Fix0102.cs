namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>W3 Fix01-02 cross-process CLI diagnostics copy (zh-CN / en-US parity).</summary>
    static partial void AddW3Fix0102Messages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("w3.diagnostics.cli.inputMissingValue", zh
            ? "参数错误：--input 缺少报告路径值（须为非空且不以 -- 开头），例如 --input \"报告 目录/运行.json\"。"
            : "Argument error: --input requires a report path value (non-empty and not starting with --), for example --input \"reports/run.json\".");
        catalog.Add("w3.diagnostics.cli.outMissingValue", zh
            ? "参数错误：--diagnostics-out 缺少报告路径值（须为非空且不以 -- 开头），例如 --diagnostics-out \"报告 目录/运行.json\"。"
            : "Argument error: --diagnostics-out requires a report path value (non-empty and not starting with --), for example --diagnostics-out \"reports/run.json\".");

        catalog.Add("w3.diagnostics.cli.inputErrorNotFound", zh
            ? "无法读取诊断报告：输入文件不存在 [diagnostics_input_not_found]：{0}"
            : "Could not read diagnostics report: input file not found [diagnostics_input_not_found]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorUnreadable", zh
            ? "无法读取诊断报告：输入不是可读的普通文件 [diagnostics_input_unreadable]：{0}"
            : "Could not read diagnostics report: input is not a readable regular file [diagnostics_input_unreadable]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorTooLarge", zh
            ? "诊断报告超过读取上限 [diagnostics_input_too_large]：{0}"
            : "Diagnostics report exceeds the read limit [diagnostics_input_too_large]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorInvalid", zh
            ? "诊断报告不是合法的 JSON 根对象或 runs 无效 [diagnostics_input_invalid]：{0}"
            : "Diagnostics report is not a valid JSON root object or has invalid runs [diagnostics_input_invalid]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorVersionUnsupported", zh
            ? "诊断报告 schemaVersion 不受支持（需要 1）[diagnostics_input_version_unsupported]：{0}"
            : "Diagnostics report schemaVersion is unsupported (expected 1) [diagnostics_input_version_unsupported]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorProjectMismatch", zh
            ? "诊断报告属于其他项目，已拒绝读取 [diagnostics_project_mismatch]：{0}"
            : "Diagnostics report belongs to another project and was rejected [diagnostics_project_mismatch]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorTimeout", zh
            ? "读取或校验诊断报告超时 [diagnostics_input_timeout]：{0}"
            : "Reading or validating the diagnostics report timed out [diagnostics_input_timeout]: {0}");
        catalog.Add("w3.diagnostics.cli.inputErrorTooSmall", zh
            ? "当前 --max-bytes 不足以容纳报告骨架 [diagnostics_export_max_bytes_too_small]：{0}"
            : "The current --max-bytes cannot fit the report skeleton [diagnostics_export_max_bytes_too_small]: {0}");

        catalog.Add("w3.diagnostics.cli.outErrorFileExists", zh
            ? "未写入诊断报告：目标文件已存在，未覆盖 [diagnostics_file_exists]：{0}"
            : "Diagnostics report was not written: target file already exists and was not overwritten [diagnostics_file_exists]: {0}");
        catalog.Add("w3.diagnostics.cli.outErrorWriteFailed", zh
            ? "写入诊断报告失败 [diagnostics_write_failed]：{0}（{1}）"
            : "Failed to write diagnostics report [diagnostics_write_failed]: {0} ({1})");
        catalog.Add("w3.diagnostics.cli.outTruncatedFlags", zh
            ? "已按上限截断：runs={0}，events={1}，bytes={2}"
            : "Truncated by limits: runs={0}, events={1}, bytes={2}");

        catalog.Add("w3.diagnostics.cli.warnExportFailed", zh
            ? "警告：未留存诊断报告，导出失败 [diagnostics_export_failed]：{0}"
            : "Warning: diagnostics report was not saved because export failed [diagnostics_export_failed]: {0}");
        catalog.Add("w3.diagnostics.cli.warnFileExists", zh
            ? "警告：未留存诊断报告，目标文件已存在且未覆盖 [diagnostics_file_exists]：{0}"
            : "Warning: diagnostics report was not saved because the target file already exists and was not overwritten [diagnostics_file_exists]: {0}");
        catalog.Add("w3.diagnostics.cli.warnWriteFailed", zh
            ? "警告：未留存诊断报告，写入失败 [diagnostics_write_failed]：{0}（{1}）"
            : "Warning: diagnostics report was not saved because writing failed [diagnostics_write_failed]: {0} ({1})");

        catalog.Add("w3.diagnostics.cli.scopeHintText", zh
            ? "提示：当前命令仅读取本进程内存（默认不跨进程留存）；如需跨进程查看，请在同步时加 `--diagnostics-out <path>` 并在此传入 `--input <path>`。"
            : "Hint: this command reads only the current process memory (nothing is retained across processes by default); to inspect another process's run, add `--diagnostics-out <path>` when syncing and pass `--input <path>` here.");
        catalog.Add("w3.diagnostics.cli.scopeHintReportFile", zh
            ? "提示：该摘要来自 --input 指定的脱敏报告文件；读取时已校验项目、按当前筛选与上限重新裁剪，并重新执行脱敏边界。"
            : "Hint: this summary comes from the redacted report file named by --input; reading re-validated the project, re-applied filters and limits, and re-ran the redaction boundary.");
        catalog.Add("w3.diagnostics.cli.inputFileScope", zh
            ? "来源: report_file（{0}）；retentionScope={1}；已按当前项目校验、重新脱敏、筛选与裁剪。"
            : "Source: report_file ({0}); retentionScope={1}; project-validated, re-redacted, filtered and trimmed.");
        catalog.Add("w3.diagnostics.cli.inputEmpty", zh
            ? "报告文件中当前项目与表筛选下没有运行记录（未读取当前进程内存）。"
            : "The report file has no runs for this project and table filter (current process memory was not read).");
        catalog.Add("w3.diagnostics.cli.inputRunDetail", zh
            ? "  首错摘要: {0} | 读取行数: {1} | 写入行数: {2}"
            : "  first error summary: {0} | rows read: {1} | rows loaded: {2}");

        catalog.Add("w3.diagnostics.cli.outUsage", zh
            ? "跨进程留存：在 sync-full、sync-inc 或 inspect 上加 --diagnostics-out <路径>（缺省不留存任何文件，目标已存在时不覆盖）；运行摘要收尾后，成功或可控失败均写入一次脱敏报告。诊断导出失败、文件已存在或不可写只向 stderr 告警并写日志（diagnostics_export_failed / diagnostics_file_exists / diagnostics_write_failed），绝不改变主命令退出码（取消仍为 130）。"
            : "Cross-process retention: add --diagnostics-out <path> to sync-full, sync-inc or inspect (by default no file is retained and existing files are never overwritten). After the run summary, one redacted report is written for success or controlled failure. Export failure, existing files or unwritable targets only warn on stderr and in the log (diagnostics_export_failed / diagnostics_file_exists / diagnostics_write_failed) and never change the primary exit code (cancellation stays 130).");
        catalog.Add("w3.diagnostics.cli.inputUsage", zh
            ? "读取已有报告：在 diagnostics summary|export 后加 --input <路径>（支持含中文与空格的路径）；不传 --input 时仅读取当前进程内存并在 JSON 中给出 source/hint。summary 可用 --table、--limit N、--max-runs/--max-events/--max-bytes/--timeout-ms；export 可用 --preview（仅打印到 stdout，绝不写文件）、--max-runs/--max-events/--max-bytes/--timeout-ms，或 --out <路径> 做原子非覆盖写入。输入损坏、超限或跨项目均在 stderr 报告机器码并以退出码 2 拒绝（超时为 1）。"
            : "Reading an existing report: add --input <path> to diagnostics summary|export (Chinese and space-containing paths work); without --input only current process memory is read and JSON carries source/hint. summary accepts --table, --limit N and --max-runs/--max-events/--max-bytes/--timeout-ms; export accepts --preview (stdout only, never writes a file), --max-runs/--max-events/--max-bytes/--timeout-ms, or --out <path> for an atomic no-overwrite write. Corrupt, oversized or cross-project input is rejected on stderr with a machine code and exit code 2 (timeout is 1).");
    }
}
