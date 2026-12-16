namespace LetheWake.Core.Localization;

public static partial class Messages
{
    public static string? ExplainFailure(AppLanguage language, string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return detail;
        var end = detail.IndexOf(':');
        var key = "error." + (end < 0 ? detail : detail[..end]);
        return GetCatalog(language).TryGetValue(key, out var hint) ? $"{hint} {detail}" : detail;
    }

    private static void AddHostMessages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("web.host.unmappedLegacy", zh ? "未导入的旧进度" : "Unmapped legacy checkpoints");
        catalog.Add("error.initialization_required", zh ? "先执行全量同步，或核实增量起点。" : "Run a full sync or verify the starting position.");
        catalog.Add("error.legacy_already_imported", zh ? "这条旧进度已被其他映射导入。" : "Another mapping already imported this checkpoint.");
        catalog.Add("error.legacy_mapping_mismatch", zh ? "旧进度授权与当前映射不匹配。" : "The approved legacy mapping does not match.");
        catalog.Add("error.legacy_checkpoint_missing", zh ? "找不到指定的旧进度。" : "The legacy checkpoint is missing.");
        catalog.Add("error.mapping_has_unfinished_work", zh ? "先用原配置核实未完成的批次与待办。" : "Resolve outstanding batches and operations under the prior mapping.");
        catalog.Add("error.load_pending", zh ? "写入尚未确认，请保留原标签。" : "The write is unconfirmed. Keep the original label.");
        catalog.Add("error.load_failed", zh ? "Doris 拒绝了本批写入。" : "Doris rejected this batch.");
        catalog.Add("error.load_count_unverified", zh ? "行数未核实，请检查过滤行与导入历史。" : "Check filtered rows and load history before advancing.");
        catalog.Add("error.target_busy", zh ? "目标表正在使用，稍后再试。" : "The target table is busy. Retry later.");
        catalog.Add("error.budget_busy", zh ? "其他任务正在使用资源，请稍后再试。" : "Resources are in use. Retry later.");
        catalog.Add("error.budget_exceeded", zh ? "本次任务超出资源预算，请调整并发或批量。" : "The run exceeds its resource limits. Adjust concurrency or batch size.");
        catalog.Add("error.source_schema_changed", zh ? "源表结构已变更，请核对投影与目标列。" : "Review the changed schema, projection and target columns.");
        catalog.Add("error.target_key_missing", zh ? "源数据缺少完整目标键。" : "A target key field is missing.");
        catalog.Add("error.target_key_required", zh ? "请配置可靠的主键。" : "Configure a verified primary key.");
        catalog.Add("error.mlog_sequence_gap", zh ? "日志序号不连续，已暂停推进和清理。" : "A log sequence gap blocks progress and cleanup.");
        catalog.Add("error.mlog_explicit_sequence_required", zh ? "请核实上次已处理的日志序号。" : "Verify the last processed log sequence.");
        catalog.Add("error.partition_checksum_required", zh ? "补数前请配置校验列。" : "Configure checksum columns before repair.");
        catalog.Add("error.temporary_partition_mismatch", zh ? "临时分区核对失败，已保留正式分区。" : "Temporary partition verification failed. The original was retained.");
        catalog.Add("error.partition_recheck_failed", zh ? "替换后复核未通过，请检查正式分区。" : "Post-swap verification failed. Check the live partition.");
        catalog.Add("error.partition_outcome_unknown", zh ? "分区替换结果待确认。" : "Partition replacement is unconfirmed.");
        catalog.Add("error.source_partition_changed", zh ? "读取期间源分区已变化，请重新核对。" : "The source changed during repair. Recheck the partition.");
        catalog.Add("error.resume_sync_before_repair", zh ? "请先恢复尚未完成的同步。" : "Resume the unfinished sync before repair.");
        catalog.Add("error.recovery_content_changed", zh ? "批次内容已变化，请先核对目标数据。" : "Batch content changed. Reconcile the target first.");
        catalog.Add("error.recovery_batches_missing", zh ? "无法重现原批次，请先对账。" : "Original batches are missing. Reconcile the target first.");
        catalog.Add("error.recovery_mode_required", zh ? "请用原同步模式恢复。" : "Resume with the original sync mode.");
        catalog.Add("error.manual_review_required", zh ? "请人工核实脚本执行结果。" : "Review the script outcome manually.");
        catalog.Add("error.pending_operation_failed", zh ? "下游操作未完成，请查看待办。" : "A downstream operation failed. Check pending work.");
        catalog.Add("error.invalid_mlog_configuration", zh ? "请核对日志表、专属使用和清理设置。" : "Check the log table, exclusive ownership and cleanup settings.");
        catalog.Add("error.invalid_initial_position", zh ? "起点与增量策略不匹配。" : "The initial position is incompatible with the incremental strategy.");
        catalog.Add("error.invalid_pipeline_limits", zh ? "请核对并发、批量和巡检参数。" : "Review concurrency, batch size and inspection settings.");
        catalog.Add("host.legacyUnmapped", zh
            ? "[{0}] 旧进度未导入。请对照旧配置核实源表、目标和增量起点。"
            : "[{0}] Legacy checkpoint not imported. Verify the source, target and starting position against the prior configuration.");
        catalog.Add("host.batch", zh
            ? "批次 {0} · {1} · 预期 {2} 行 · 回执 {3} 行 · {4}"
            : "Batch {0} · {1} · expected {2} rows · reported {3} rows · {4}");
        catalog.Add("host.invalid", zh ? "配置无效。{0}" : "Invalid configuration. {0}");
        catalog.Add("host.skipped", zh ? "[{0}] 未分区，已跳过按日巡检。" : "[{0}] Skipped daily inspection of an unpartitioned table.");
        catalog.Add("host.verified", zh ? "补数后复核一致 {0} 个分区，待复核 {1} 个。" : "{0} repaired partitions verified, {1} awaiting verification.");
        catalog.Add("host.inspectionSummary", zh ? "巡检 {0} 张表，跳过 {1} 张。差异 {2} 个分区，已补数 {3} 个，已复核 {4} 个。" : "Inspected {0} tables, skipped {1}. Mismatches: {2}, repaired: {3}, verified: {4}.");
        catalog.Add("host.pending", zh ? "[{0}] 管道 {1}，映射 {2}，待办 {3} 项。" : "[{0}] pipeline={1}, mapping={2}, pending={3}");
        catalog.Add("host.pendingItem", zh ? "操作 {0} · {1} · {2} · {3}" : "Operation {0} · {1} · {2} · {3}");
        catalog.Add("host.reviewUsage", zh
            ? "查看待办：pending --config <路径> [--table <管道>]\n仅在核实脚本已完整执行后使用 confirm-script --config <路径> --table <管道> --operation <ID> --mapping <映射指纹> --confirm-applied"
            : "Inspect pending operations: pending --config <path> [--table <pipeline>]\nOnly after verifying the entire script was applied: confirm-script --config <path> --table <pipeline> --operation <id> --mapping <hash> --confirm-applied");
        catalog.Add("host.reviewRejected", zh ? "核实请求未生效。{0}" : "Review not recorded. {0}");
        catalog.Add("host.reviewed", zh ? "[{0}] 已登记操作 {1} 的人工核实结果，没有重放脚本。" : "[{0}] Manual confirmation recorded for {1}. The script was not replayed.");
        catalog.Add("error.config_disk_changed", zh
            ? "磁盘上的配置文件已更改，本次修改未保存。请重启 Web 服务，重新打开配置后再编辑。"
            : "The configuration file changed on disk. Your changes were not saved. Restart the Web service and reopen the configuration before editing.");
        catalog.Add("host.stalled", zh ? "管道 {0} 在 {1} 阶段已 {2} 秒无进展，主进程心跳正常。" : "Pipeline {0} has not advanced at stage {1} for {2} seconds. The daemon is alive.");
        catalog.Add("host.rejected", zh ? "配置校验失败，守护进程仍使用版本 {0}。" : "Configuration was rejected. The daemon is still using version {0}.");
        catalog.Add("host.restart", zh ? "当前版本 {0}，切换到 {1} 需要重启守护进程。" : "Restart the daemon to apply {1}. The active version is {0}.");
        catalog.Add("web.daemon.stalled", zh ? "任务进展超时" : "Task stalled");
        catalog.Add("web.daemon.rejected", zh ? "配置更新失败" : "Configuration rejected");
        catalog.Add("web.daemon.restart", zh ? "配置待重启" : "Restart required");
        catalog.Add("web.host.config", zh ? "配置版本" : "Configuration versions");
        catalog.Add("web.host.daemon", zh ? "守护进程" : "Daemon");
        catalog.Add("web.host.saved", zh ? "Web 当前版本" : "Web version");
        catalog.Add("web.host.active", zh ? "守护进程生效版本" : "Active daemon version");
        catalog.Add("web.host.requested", zh ? "待应用版本" : "Requested version");
        catalog.Add("web.host.progress", zh ? "任务进展" : "Task progress");
        catalog.Add("web.host.lastProgress", zh ? "上次进展 {0}" : "Last progress {0}");
        catalog.Add("web.host.pump", zh ? "心跳间隔" : "Heartbeat interval");
        catalog.Add("web.host.timeout", zh ? "任务停滞阈值" : "Progress timeout");
        catalog.Add("web.host.pending", zh ? "待处理 {0} 项" : "{0} pending");
        catalog.Add("web.host.manual", zh ? "需人工核对" : "Manual review required");
        catalog.Add("web.host.confirmRequired", zh ? "请确认已核实脚本结果及映射版本。" : "Confirm the script outcome and mapping revision.");
        catalog.Add("web.host.confirmScript", zh ? "登记人工核实结果" : "Record manual verification");
        catalog.Add("web.host.scriptQuestion", zh ? "确认已在 Doris 核实脚本 {0} 的全部步骤均已执行？操作 {1} 将被关闭，不会重放脚本或修改同步进度。" : "Have you verified in Doris that every step of {0} was applied? This closes {1} without replaying the script or changing the checkpoint.");
        catalog.Add("web.host.confirmApplied", zh ? "我已核实全部执行完成" : "I verified all steps were applied");
        catalog.Add("web.host.recorded", zh ? "已登记人工核实结果" : "Manual verification recorded");
        catalog.Add("web.ui.skipped", zh ? "未分区，已跳过" : "Skipped (unpartitioned)");
        catalog.Add("web.ui.verified", zh ? "已复核" : "Verified");
        catalog.Add("web.ui.cold", zh ? "历史巡检" : "Historical check");
        catalog.Add("web.details.verified", zh ? "已复核一致" : "Verified after repair");
        catalog.Add("web.details.skipped", zh ? "未分区，已跳过" : "Skipped (unpartitioned)");
        catalog.Add("web.details.cold", zh ? "历史分区" : "Historical partitions");
        catalog.Add("web.host.invalid", zh ? "管道配置需核对" : "Review pipeline settings");
        catalog.Add("web.host.uninitialized", zh ? "待首次全量" : "Initial full sync required");
        catalog.Add("web.host.key", zh ? "管道 ID" : "Pipeline ID");
        catalog.Add("web.host.mapping", zh ? "映射指纹" : "Mapping fingerprint");
        catalog.Add("web.host.limits", zh ? "资源预算" : "Resource limits");
        catalog.Add("web.host.tables", zh ? "并发管道" : "Concurrent pipelines");
        catalog.Add("web.host.readers", zh ? "单源读取并发" : "Readers per source");
        catalog.Add("web.host.writers", zh ? "写入并发" : "Concurrent writers");
        catalog.Add("web.host.memory", zh ? "缓冲区总预算 (MiB)" : "Buffer budget (MiB)");
        catalog.Add("web.editor.initial", zh ? "首次同步" : "First sync");
        catalog.Add("web.editor.initialization", zh ? "初始化策略" : "Initialization");
        catalog.Add("web.editor.initialTime", zh ? "起始时间（含 UTC 偏移）" : "Start time with UTC offset");
        catalog.Add("web.editor.initialSequence", zh ? "已处理的日志序号" : "Last processed sequence");
        catalog.Add("web.editor.initialHint", zh ? "仅在没有兼容进度时使用。更换目标或增量策略后请核对起点。" : "Used only when no compatible checkpoint exists. Review after changing the target or strategy.");
        catalog.Add("web.editor.initialTimeHint", zh ? "例如 2026-12-12T08:00:00+08:00" : "Example: 2026-12-12T08:00:00+08:00");
        catalog.Add("web.editor.initialInvalid", zh ? "请填写有效的起始时间，并指定 UTC 偏移或 Z。" : "Enter a valid timestamp with a UTC offset or Z.");
        catalog.Add("web.editor.initialSequenceInvalid", zh ? "请填写非负的 64 位整数。" : "Enter a nonnegative 64-bit integer.");
        catalog.Add("web.editor.requireFull", zh ? "先执行全量同步" : "Require a full sync");
        catalog.Add("web.editor.fromTime", zh ? "从指定时间开始" : "From a timestamp");
        catalog.Add("web.editor.fromSequence", zh ? "从指定日志序号之后开始" : "After a log sequence");
        catalog.Add("web.editor.fromNow", zh ? "从现在开始" : "From now");
        catalog.Add("web.editor.dedicated", zh ? "此变更日志仅供当前管道使用" : "This change log belongs exclusively to this pipeline");
        catalog.Add("web.editor.dedicatedRequired", zh ? "只有专用日志可启用清理，请先核实日志归属。" : "Verify exclusive log ownership before enabling cleanup.");
    }
}
