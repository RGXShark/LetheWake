namespace LetheWake.Core.Localization;

public static partial class Messages
{
    /// <summary>W3-07 diagnostics copy (console panel, export preview and CLI). zh-CN / en-US parity.</summary>
    static partial void AddW307Messages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("w3.diagnostics.title", zh ? "运行诊断" : "Run diagnostics");
        catalog.Add("w3.diagnostics.subtitle", zh
            ? "按运行关联首错、阶段耗时与脱敏证据；运行摘要仅保留在本进程内存。"
            : "Run-linked first error, stage latency and redacted evidence; run summaries are kept in process memory only.");
        catalog.Add("w3.diagnostics.project", zh ? "项目" : "Project");
        catalog.Add("w3.diagnostics.table", zh ? "数据表" : "Table");
        catalog.Add("w3.diagnostics.runId", zh ? "运行 ID" : "Run ID");
        catalog.Add("w3.diagnostics.close", zh ? "关闭" : "Close");
        catalog.Add("w3.diagnostics.refresh", zh ? "刷新" : "Refresh");
        catalog.Add("w3.diagnostics.back", zh ? "返回运行列表" : "Back to runs");
        catalog.Add("w3.diagnostics.loading", zh ? "正在加载…" : "Loading…");
        catalog.Add("w3.diagnostics.loadError", zh ? "加载失败：{0}" : "Failed to load: {0}");
        catalog.Add("w3.diagnostics.notFound", zh
            ? "未找到该运行，或它属于另一个项目。"
            : "That run was not found, or it belongs to another project.");
        catalog.Add("w3.diagnostics.empty", zh
            ? "暂无运行诊断（仅保留本进程内最近 200 次运行）。"
            : "No run diagnostics yet (the latest 200 runs are kept in this process only).");
        catalog.Add("w3.diagnostics.runsTitle", zh ? "最近运行" : "Recent runs");
        catalog.Add("w3.diagnostics.runsCount", zh ? "共 {0} 次运行，按开始时间倒序。" : "{0} runs, newest first.");
        catalog.Add("w3.diagnostics.retention", zh
            ? "保留范围：process_memory_bounded（有界进程内存）；重启后清空，历史持久统计以 SQLite 为准。"
            : "Retention: process_memory_bounded (bounded process memory); cleared on restart, persistent history stays in SQLite.");
        catalog.Add("w3.diagnostics.status.succeeded", zh ? "成功" : "Succeeded");
        catalog.Add("w3.diagnostics.status.failed", zh ? "失败" : "Failed");
        catalog.Add("w3.diagnostics.status.running", zh ? "运行中" : "Running");
        catalog.Add("w3.diagnostics.firstErrorBadge", zh ? "首错已钉住" : "First error pinned");
        catalog.Add("w3.diagnostics.noFirstError", zh ? "无首错" : "No first error");
        catalog.Add("w3.diagnostics.firstError", zh ? "首个错误" : "First error");
        catalog.Add("w3.diagnostics.firstErrorAt", zh ? "首错时间" : "First error at");
        catalog.Add("w3.diagnostics.firstErrorCategory", zh ? "错误类别" : "Error category");
        catalog.Add("w3.diagnostics.firstErrorSummary", zh ? "首错摘要" : "First error summary");
        catalog.Add("w3.diagnostics.errorCode", zh ? "错误码" : "Error code");
        catalog.Add("w3.diagnostics.followUps", zh ? "后续事件" : "Follow-up events");
        catalog.Add("w3.diagnostics.timeline", zh ? "时间线" : "Timeline");
        catalog.Add("w3.diagnostics.noEvents", zh ? "此运行没有保留事件。" : "No events were retained for this run.");
        catalog.Add("w3.diagnostics.eventsTruncated", zh
            ? "时间线有界：已丢弃 {0} 条较早的非首错事件，首错始终保留。"
            : "Bounded timeline: {0} earlier non-first-error events were dropped; the first error is always kept.");
        catalog.Add("w3.diagnostics.eventTime", zh ? "时间" : "Time");
        catalog.Add("w3.diagnostics.eventStage", zh ? "阶段" : "Stage");
        catalog.Add("w3.diagnostics.eventCategory", zh ? "类别" : "Category");
        catalog.Add("w3.diagnostics.eventAttempt", zh ? "尝试" : "Attempt");
        catalog.Add("w3.diagnostics.eventDuration", zh ? "耗时" : "Duration");
        catalog.Add("w3.diagnostics.eventRemoteState", zh ? "远端状态" : "Remote state");
        catalog.Add("w3.diagnostics.eventLabel", zh ? "批次标签" : "Batch label");
        catalog.Add("w3.diagnostics.eventId", zh ? "事件 ID" : "Event ID");
        catalog.Add("w3.diagnostics.eventDetails", zh ? "详情" : "Details");
        catalog.Add("w3.diagnostics.eventTransaction", zh ? "事务" : "Transaction");
        catalog.Add("w3.diagnostics.eventNode", zh ? "节点" : "Node");
        catalog.Add("w3.diagnostics.eventRetry", zh ? "重试原因" : "Retry");
        catalog.Add("w3.diagnostics.eventCancel", zh ? "取消原因" : "Cancel");
        catalog.Add("w3.diagnostics.events", zh ? "事件" : "Events");
        catalog.Add("w3.diagnostics.startedAt", zh ? "开始时间" : "Started");
        catalog.Add("w3.diagnostics.finishedAt", zh ? "结束时间" : "Finished");
        catalog.Add("w3.diagnostics.wallClock", zh ? "墙钟耗时" : "Wall clock");
        catalog.Add("w3.diagnostics.mode", zh ? "模式" : "Mode");
        catalog.Add("w3.diagnostics.compression", zh ? "压缩" : "Compression");
        catalog.Add("w3.diagnostics.compressionIntent", zh ? "压缩意图" : "Compression intent");
        catalog.Add("w3.diagnostics.effectiveCompression", zh ? "实际压缩" : "Effective compression");
        catalog.Add("w3.diagnostics.compressionDegraded", zh ? "降级原因" : "Degraded reason");
        catalog.Add("w3.diagnostics.compression.none", zh ? "未压缩" : "None");
        catalog.Add("w3.diagnostics.compression.gzip", "GZip");
        catalog.Add("w3.diagnostics.compression.zstd", "Zstd");
        catalog.Add("w3.diagnostics.batchesAttempted", zh ? "已尝试批次" : "Batches attempted");
        catalog.Add("w3.diagnostics.batchesVerified", zh ? "已核验批次" : "Batches verified");
        catalog.Add("w3.diagnostics.retries", zh ? "重试" : "Retries");
        catalog.Add("w3.diagnostics.rawBytes", zh ? "原始字节" : "Raw bytes");
        catalog.Add("w3.diagnostics.compressedBytes", zh ? "压缩字节" : "Compressed bytes");
        catalog.Add("w3.diagnostics.rowsRead", zh ? "读取行数" : "Rows read");
        catalog.Add("w3.diagnostics.rowsLoaded", zh ? "写入行数" : "Rows loaded");
        catalog.Add("w3.diagnostics.throughput", zh ? "吞吐" : "Throughput");
        catalog.Add("w3.diagnostics.rowsPerSecond", zh ? "行/秒" : "rows/s");
        catalog.Add("w3.diagnostics.bytesPerSecond", zh ? "字节/秒" : "B/s");
        catalog.Add("w3.diagnostics.throughputHint", zh
            ? "按写入行数（无写入时用读取行数）与墙钟耗时计算。"
            : "Computed from loaded rows (or read rows when none loaded) over wall-clock time.");
        catalog.Add("w3.diagnostics.totalDuration", zh ? "合计" : "Total");
        catalog.Add("w3.diagnostics.sampleCount", zh ? "样本" : "Samples");
        catalog.Add("w3.diagnostics.methodology", zh ? "口径" : "Methodology");
        catalog.Add("w3.diagnostics.methodologyNearestRank", zh ? "最近秩（nearest-rank）" : "Nearest-rank");
        catalog.Add("w3.diagnostics.window", zh ? "时间范围" : "Window");
        catalog.Add("w3.diagnostics.windowStart", zh ? "范围起" : "Window start");
        catalog.Add("w3.diagnostics.windowEnd", zh ? "范围止" : "Window end");
        catalog.Add("w3.diagnostics.p50", "P50");
        catalog.Add("w3.diagnostics.p95", "P95");
        catalog.Add("w3.diagnostics.p99", "P99");
        catalog.Add("w3.diagnostics.stageBreakdown", zh ? "阶段耗时分解" : "Stage latency breakdown");
        catalog.Add("w3.diagnostics.stageNote", zh
            ? "各阶段独立聚合真实样本，并行阶段耗时不相加；墙钟耗时单独显示。"
            : "Each stage aggregates its own real samples; parallel stage durations are never summed. Wall clock is shown separately.");
        catalog.Add("w3.diagnostics.stageNoteShort", zh
            ? "最近秩分位；未采集的阶段显示“未采集”，绝不以 0 代替。"
            : "Nearest-rank percentiles; uncollected stages show “Not collected” and are never 0.");
        catalog.Add("w3.diagnostics.notCollected", zh ? "未采集" : "Not collected");
        catalog.Add("w3.diagnostics.stage.read", zh ? "读取" : "Read");
        catalog.Add("w3.diagnostics.stage.encode", zh ? "编码" : "Encode");
        catalog.Add("w3.diagnostics.stage.compress", zh ? "压缩" : "Compress");
        catalog.Add("w3.diagnostics.stage.upload", zh ? "上传" : "Upload");
        catalog.Add("w3.diagnostics.stage.confirm", zh ? "确认" : "Confirm");
        catalog.Add("w3.diagnostics.stage.query_state", zh ? "查询状态" : "Query state");
        catalog.Add("w3.diagnostics.stage.persist", zh ? "持久化" : "Persist");
        catalog.Add("w3.diagnostics.eventStage.unspecified", zh ? "未指定" : "Unspecified");
        catalog.Add("w3.diagnostics.eventStage.read", zh ? "读取" : "Read");
        catalog.Add("w3.diagnostics.eventStage.channel_wait", zh ? "等待通道" : "Channel wait");
        catalog.Add("w3.diagnostics.eventStage.encode", zh ? "编码" : "Encode");
        catalog.Add("w3.diagnostics.eventStage.compress", zh ? "压缩" : "Compress");
        catalog.Add("w3.diagnostics.eventStage.request", zh ? "请求" : "Request");
        catalog.Add("w3.diagnostics.eventStage.redirect", zh ? "重定向" : "Redirect");
        catalog.Add("w3.diagnostics.eventStage.response", zh ? "响应" : "Response");
        catalog.Add("w3.diagnostics.eventStage.parse", zh ? "解析" : "Parse");
        catalog.Add("w3.diagnostics.eventStage.query_state", zh ? "查询状态" : "Query state");
        catalog.Add("w3.diagnostics.eventStage.query_history", zh ? "查询历史" : "Query history");
        catalog.Add("w3.diagnostics.eventStage.validate", zh ? "校验" : "Validate");
        catalog.Add("w3.diagnostics.eventStage.persist", zh ? "持久化" : "Persist");
        catalog.Add("w3.diagnostics.totalRuns", zh ? "运行数" : "Runs");
        catalog.Add("w3.diagnostics.metricsTitle", zh ? "项目指标" : "Project metrics");
        catalog.Add("w3.diagnostics.metricsNote", zh
            ? "仅聚合本进程保留的已完成运行；项目严格隔离，阶段分位使用最近秩口径。"
            : "Aggregates only completed runs retained in this process; strictly project-scoped, with nearest-rank stage percentiles.");
        catalog.Add("w3.diagnostics.projectMismatch", zh
            ? "当前项目已切换，请重新打开运行诊断。"
            : "The current project has changed; reopen run diagnostics.");
        catalog.Add("w3.diagnostics.suggestions", zh ? "建议" : "Next steps");
        catalog.Add("w3.diagnostics.suggestion.check_remote_state", zh
            ? "先向远端核实事务或批次状态，再决定后续动作。"
            : "Verify the transaction or batch state remotely before acting.");
        catalog.Add("w3.diagnostics.suggestion.retry_only_after_verification", zh
            ? "仅在核实后重试；不要盲目重发。"
            : "Retry only after verification; never resend blindly.");
        catalog.Add("w3.diagnostics.suggestion.do_not_resubmit_unknown", zh
            ? "原事务为 UNKNOWN 时不得重发。"
            : "Never resubmit when the original transaction is UNKNOWN.");
        catalog.Add("w3.diagnostics.suggestion.do_not_force_success", zh
            ? "不要把补查返回的 success 当作原事务成功。"
            : "Do not treat a recheck success as the original transaction succeeding.");
        catalog.Add("w3.diagnostics.suggestion.check_credentials_permission", zh
            ? "检查凭据与权限配置（勿把凭据粘贴到报告）。"
            : "Check credential and permission settings (never paste credentials into a report).");
        catalog.Add("w3.diagnostics.suggestion.fix_configuration", zh
            ? "修正配置后重新执行。"
            : "Fix the configuration and rerun.");
        catalog.Add("w3.diagnostics.suggestion.inspect_redacted_summary", zh
            ? "查看已脱敏的摘要与时间线定位原因。"
            : "Inspect the redacted summary and timeline to locate the cause.");
        catalog.Add("w3.diagnostics.suggestion.verify_target_capability", zh
            ? "核实目标端能力与数据格式。"
            : "Verify target capability and data format.");
        catalog.Add("w3.diagnostics.suggestion.inspect_timeline", zh
            ? "检查时间线中的首个错误与后续事件。"
            : "Inspect the first error and follow-up events in the timeline.");
        catalog.Add("w3.diagnostics.suggestion.recheck_after_fix", zh
            ? "修复后重新检查批次状态。"
            : "Recheck the batch state after the fix.");
        catalog.Add("w3.diagnostics.noSuggestions", zh ? "无额外建议。" : "No additional suggestions.");
        catalog.Add("w3.diagnostics.viewRun", zh ? "查看" : "Open");
        catalog.Add("w3.diagnostics.droppedEvents", zh ? "已丢弃事件" : "Dropped events");
        catalog.Add("w3.diagnostics.bufferStats", zh ? "缓冲统计" : "Buffer statistics");
        catalog.Add("w3.diagnostics.status", zh ? "状态" : "Status");
        catalog.Add("w3.diagnostics.none", "—");

        catalog.Add("w3.diagnostics.export.title", zh ? "脱敏报告导出" : "Redacted report export");
        catalog.Add("w3.diagnostics.export.note", zh
            ? "预览只读；导出下载与预览使用同一 schemaVersion: 1 口径，并对整棵 JSON 树递归脱敏。"
            : "Preview is read-only; download uses the same schemaVersion: 1 report, with recursive redaction over the whole JSON tree.");
        catalog.Add("w3.diagnostics.export.maxRuns", zh ? "最多运行数" : "Max runs");
        catalog.Add("w3.diagnostics.export.maxEvents", zh ? "最多事件数" : "Max events");
        catalog.Add("w3.diagnostics.export.maxBytes", zh ? "最大字节数" : "Max bytes");
        catalog.Add("w3.diagnostics.export.timeoutMs", zh ? "超时 (ms)" : "Timeout (ms)");
        catalog.Add("w3.diagnostics.export.preview", zh ? "预览脱敏报告" : "Preview redacted report");
        catalog.Add("w3.diagnostics.export.download", zh ? "下载 JSON 报告" : "Download JSON report");
        catalog.Add("w3.diagnostics.export.previewing", zh ? "正在生成预览…" : "Building preview…");
        catalog.Add("w3.diagnostics.export.downloading", zh ? "正在准备下载…" : "Preparing download…");
        catalog.Add("w3.diagnostics.export.previewReady", zh
            ? "预览已生成：{0} 字节，{1} 次运行，{2} 条事件。"
            : "Preview ready: {0} bytes, {1} runs, {2} events.");
        catalog.Add("w3.diagnostics.export.truncated", zh
            ? "已按上限截断：runs={0}，events={1}，bytes={2}"
            : "Truncated by bounds: runs={0}, events={1}, bytes={2}");
        catalog.Add("w3.diagnostics.export.previewFailed", zh ? "预览失败：{0}" : "Preview failed: {0}");
        catalog.Add("w3.diagnostics.export.downloadFailed", zh ? "下载失败：{0}" : "Download failed: {0}");
        catalog.Add("w3.diagnostics.export.busy", zh
            ? "已有导出正在生成，请稍后重试。"
            : "Another export is being generated; try again shortly.");
        catalog.Add("w3.diagnostics.export.timeout", zh
            ? "生成超时，请减少上限或缩小筛选范围。"
            : "Generation timed out; reduce the limits or narrow the filter.");
        catalog.Add("w3.diagnostics.export.tooSmall", zh
            ? "最大字节数不足以容纳报告骨架，请增大 maxBytes。"
            : "maxBytes is too small for the report skeleton; increase it.");
        catalog.Add("w3.diagnostics.export.downloadStarted", zh
            ? "已开始下载脱敏报告。"
            : "The redacted report download has started.");
        catalog.Add("w3.diagnostics.export.previewTitle", zh ? "脱敏预览（JSON）" : "Redacted preview (JSON)");
        catalog.Add("w3.diagnostics.export.limitsInvalid", zh
            ? "上限必须为正整数（maxEvents 可为 0）。"
            : "Limits must be positive integers (maxEvents may be 0).");
        catalog.Add("w3.diagnostics.export.generatedAt", zh ? "生成时间" : "Generated at");
        catalog.Add("w3.diagnostics.export.schema", zh ? "报告版本" : "Schema");

        catalog.Add("w3.diagnostics.cli.usage", zh
            ? "用法：lethewake diagnostics summary|export --config <path> [选项]"
            : "Usage: lethewake diagnostics summary|export --config <path> [options]");
        catalog.Add("w3.diagnostics.cli.usage.summary",
            "lethewake diagnostics summary --config <path> [--table <name>] [--limit 20] [--json] [--lang zh-CN|en-US]");
        catalog.Add("w3.diagnostics.cli.usage.export",
            "lethewake diagnostics export --config <path> [--table <name>] [--out <path>] [--preview] [--max-events 200] [--max-runs 50] [--max-bytes 1048576] [--timeout-ms 5000] [--json]");
        catalog.Add("w3.diagnostics.cli.unknownSubcommand", zh
            ? "未知 diagnostics 子命令：{0}。{1}"
            : "Unknown diagnostics subcommand: {0}. {1}");
        catalog.Add("w3.diagnostics.cli.summaryTitle", zh
            ? "运行诊断摘要（项目 {0}，表 {1}）"
            : "Run diagnostics summary (project {0}, table {1})");
        catalog.Add("w3.diagnostics.cli.allTables", zh ? "全部" : "all");
        catalog.Add("w3.diagnostics.cli.retention", zh
            ? "保留范围：process_memory_bounded（仅本进程内存；重启后清空）。"
            : "Retention: process_memory_bounded (process memory only; cleared on restart).");
        catalog.Add("w3.diagnostics.cli.empty", zh
            ? "当前进程内没有可用的运行诊断。"
            : "No run diagnostics are available in this process.");
        catalog.Add("w3.diagnostics.cli.runLine", zh
            ? "{0} | {1} | 表 {2} | 墙钟 {3} ms | 首错 {4}"
            : "{0} | {1} | table {2} | wall clock {3} ms | first error {4}");
        catalog.Add("w3.diagnostics.cli.stageLine", zh
            ? "{0}: 样本 {1}，P50 {2}，P95 {3}，P99 {4}，合计 {5} ms，口径 {6}"
            : "{0}: samples {1}, P50 {2}, P95 {3}, P99 {4}, total {5} ms, methodology {6}");
        catalog.Add("w3.diagnostics.cli.stageNotCollected", zh ? "{0}: 未采集" : "{0}: not collected");
        catalog.Add("w3.diagnostics.cli.noFirstError", zh ? "无首错" : "no first error");
        catalog.Add("w3.diagnostics.cli.limitInvalid", zh
            ? "--limit 必须是 1..200 的整数。"
            : "--limit must be an integer in 1..200.");
        catalog.Add("w3.diagnostics.cli.numberInvalid", zh
            ? "{0} 必须是 {1}..{2} 的整数。"
            : "{0} must be an integer in {1}..{2}.");
        catalog.Add("w3.diagnostics.cli.optionMissing", zh
            ? "{0} 缺少参数值。"
            : "{0} requires a value.");
        catalog.Add("w3.diagnostics.cli.previewNoOut", zh
            ? "--preview 是只读预览，不能与 --out 同用。"
            : "--preview is read-only and cannot be combined with --out.");
        catalog.Add("w3.diagnostics.cli.exported", zh
            ? "已写入脱敏报告：{0}（{1} 字节，{2} 次运行，{3} 条事件）"
            : "Redacted report written: {0} ({1} bytes, {2} runs, {3} events)");
        catalog.Add("w3.diagnostics.cli.exportFailed", zh ? "导出失败：{0}" : "Export failed: {0}");
        catalog.Add("w3.diagnostics.cli.writeFailed", zh ? "写入失败：{0}" : "Write failed: {0}");
        catalog.Add("w3.diagnostics.cli.truncated", zh
            ? "已按上限截断：runs={0}，events={1}，bytes={2}"
            : "Truncated by bounds: runs={0}, events={1}, bytes={2}");
        catalog.Add("w3.diagnostics.cli.timeout", zh ? "生成超时。" : "Generation timed out.");
    }
}
