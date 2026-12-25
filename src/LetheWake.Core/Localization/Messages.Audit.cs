namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddAuditMessages(Dictionary<string,string> catalog, bool zh)
    {
        catalog.Add("preflight.code.nullable_update_time", zh ? "更新时间允许为空，增量可能漏行。" : "Null timestamps may be missed by incremental reads.");
        catalog.Add("preflight.next.compare_all_rows", zh ? "核实更新时间规则并安排周期性全量对账。" : "Check timestamp coverage and schedule recurring comparisons.");
        catalog.Add("web.replica.unconfirmedSwitch", zh ? "视图切换尚未确认。请先核实当前代际，不要重复发布。" : "Switch unconfirmed. Check the current generation before publishing again.");
        catalog.Add("web.replica.isolatedBuild", zh ? "已有 {0} 批确认，另有回执未确认。重试时将隔离旧副本。" : "{0} batches confirmed. A pending write requires a fresh isolated replica.");
        catalog.Add("web.replica.resumeBuild", zh ? "已确认 {0} 批。重试原操作时会核对内容并跳过已确认批次。" : "{0} batches confirmed. Retry the same operation to validate and skip them.");
        catalog.Add("web.audit.isolate", zh ? "查看独立副本与回滚选项" : "Review isolated replicas and rollback");
        catalog.Add("web.audit.All", zh ? "全部差异" : "All differences");
        catalog.Add("web.audit.maxDelayPercent", zh ? "延迟增幅目标 (%)" : "Delay increase target (%)");
        catalog.Add("web.audit.windowStartHourUtc", zh ? "开始整点 (UTC)" : "Start hour (UTC)");
        catalog.Add("web.audit.windowEndHourUtc", zh ? "结束整点 (UTC)" : "End hour (UTC)");
        catalog.Add("web.audit.policy", zh ? "核验策略与资源" : "Verification and resources");
        catalog.Add("web.audit.Auto", zh ? "自动检测" : "Detect automatically");
        catalog.Add("web.audit.Required", zh ? "强制回读" : "Require readback");
        catalog.Add("web.audit.Shared", zh ? "共享表（保护）" : "Shared (protected)");
        catalog.Add("web.audit.Exclusive", zh ? "专属表（仍需隔离与授权）" : "Dedicated (fencing and approval required)");
        catalog.Add("web.audit.strictHistory", zh ? "历史差异暂停同步" : "Pause on historical differences");
        catalog.Add("web.audit.allowDegraded", zh ? "失去回读能力时允许降级" : "Allow degraded verification");
        catalog.Add("web.audit.intervalHours", zh ? "对账周期（小时）" : "Interval (hours)");
        catalog.Add("web.audit.memoryMiB", zh ? "内存预算 MiB" : "Memory MiB");
        catalog.Add("web.audit.tempMiB", zh ? "临时空间 MiB" : "Temporary storage MiB");
        catalog.Add("web.audit.maxRowsPerSecond", zh ? "每秒扫描行数上限" : "Scan rows per second");
        catalog.Add("web.audit.save", zh ? "保存策略" : "Save policy");
        catalog.Add("web.ui.audit", zh ? "数据核对" : "Data checks");
        catalog.Add("web.audit.compare", zh ? "全量对账" : "Compare all rows");
        catalog.Add("web.audit.explain", zh ? "扫描完整源表与目标表，可能增加读取负载。只生成脱敏差异，不修改数据。" : "Read both tables in full and report masked differences. This adds read load and does not modify either table.");
        catalog.Add("web.audit.observed_equal", zh ? "本次读取内容相同" : "Observed rows match");
        catalog.Add("web.audit.observed_difference", zh ? "发现差异" : "Differences found");
        catalog.Add("web.audit.warning", zh ? "两端独立读取。并发变化可能影响结果，不能据此自动删除。" : "Independent snapshots may include concurrent changes. Automatic deletion is disabled.");
        catalog.Add("web.audit.audit_shared", zh ? "共享目标只报告差异，禁止自动删除。" : "Shared target. Differences are reported only.");
        catalog.Add("web.audit.audit_fence_required", zh ? "未证明写入隔离。保留目标，核对独立副本后再切换。" : "Writer isolation unproven. Review an isolated replica before switching.");
        catalog.Add("web.audit.audit_expired", zh ? "本次核对结果已过期，请重新核对。" : "Evidence expired. Compare again.");
        catalog.Add("web.audit.failed", zh ? "无法完成对账，请检查权限、窗口、映射和资源限制。" : "Comparison unavailable. Check privileges, window, mappings and resource limits.");
        catalog.Add("web.audit.running", zh ? "正在对账，可在任务中查看进度。" : "Comparing tables. See Tasks for progress.");
        catalog.Add("web.audit.page", zh ? "第 {0} 页" : "Page {0}");
        catalog.Add("web.audit.prev", zh ? "上一页" : "Previous");
        catalog.Add("web.audit.next", zh ? "下一页" : "Next");
        catalog.Add("web.audit.Missing", zh ? "缺失" : "Missing");
        catalog.Add("web.audit.Extra", zh ? "多余" : "Extra");
        catalog.Add("web.audit.Changed", zh ? "字段差异" : "Changed");
        catalog.Add("web.audit.keys", zh ? "脱敏键" : "Masked key");
        catalog.Add("web.audit.columns", zh ? "差异列" : "Columns");
        catalog.Add("web.audit.source", zh ? "源行数" : "Source rows");
        catalog.Add("web.audit.target", zh ? "目标行数" : "Target rows");
        catalog.Add("web.audit.Unchecked", zh ? "尚未核验" : "Not verified");
        catalog.Add("web.audit.ReceiptOnly", zh ? "仅确认写入回执，未核对内容" : "Receipt only, content unchecked");
        catalog.Add("web.audit.ChangedKeys", zh ? "本轮变更键已核验" : "Changed keys verified");
        catalog.Add("web.audit.Unavailable", zh ? "无法核验，水位已暂停" : "Verification unavailable, checkpoint held");
        catalog.Add("web.audit.Mismatch", zh ? "本轮数据不一致" : "Current data mismatch");
        catalog.Add("web.audit.Deferred", zh ? "已降级，等待补核" : "Degraded, recheck pending");
        catalog.Add("web.audit.FullMatch", zh ? "全量核验一致" : "Fully verified");
        catalog.Add("web.audit.Inconclusive", zh ? "证据不足" : "Inconclusive");
        catalog.Add("web.audit.risk", zh ? "时间增量可能漏掉空时间、回溯窗口外的更新和物理删除。普通全量补写可能保留多余行。" : "Timestamp sync may miss null timestamps, late changes and deletes. Full upserts may retain extra rows.");
        catalog.Add("web.audit.mode", zh ? "核验间隔 {0} 小时 · 内存预算 {1} MiB · 临时盘 {2} MiB" : "Every {0} h · memory budget {1} MiB · temporary storage {2} MiB");
        catalog.Add("error.verification_mismatch", zh ? "本轮目标数据与期望不符，已暂停提交。" : "Target data differs. Checkpoint held.");
        catalog.Add("error.verification_unavailable", zh ? "无法回读核验，请检查权限。" : "Readback unavailable. Check permissions.");
        catalog.Add("error.verification_history_blocked", zh ? "严格模式下需先处理历史差异。" : "Resolve historical differences in strict mode.");
        catalog.Add("error.audit_unavailable", zh ? "对账未完成。" : "Comparison not completed.");
    }
}
