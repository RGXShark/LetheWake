namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddReplicaMessages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("web.ui.replica", zh ? "独立副本" : "Replica");
        catalog.Add("web.replica.title", zh ? "读取视图" : "Reader view");
        catalog.Add("web.replica.inactive", zh ? "尚未发布" : "Not published");
        catalog.Add("web.replica.active", zh ? "使用中" : "Live");
        catalog.Add("web.replica.open", zh ? "版本详情" : "Version details");
        catalog.Add("web.replica.physical", zh ? "物理表" : "Physical table");
        catalog.Add("web.replica.digest", zh ? "内容摘要" : "Content digest");
        catalog.Add("web.replica.waiting", zh ? "待发布" : "Ready to publish");
        catalog.Add("web.replica.previous", zh ? "可回滚" : "Previous");
        catalog.Add("web.replica.version", zh ? "版本" : "Version");
        catalog.Add("web.replica.created", zh ? "构建时间" : "Built");
        catalog.Add("web.replica.rows", zh ? "总行数" : "Rows");
        catalog.Add("web.replica.upserts", zh ? "新增或更新" : "Upserts");
        catalog.Add("web.replica.deletes", zh ? "删除" : "Deletes");
        catalog.Add("web.replica.batches", zh ? "写入批次" : "Batches");
        catalog.Add("web.replica.actions", zh ? "操作" : "Actions");
        catalog.Add("web.replica.status", zh ? "刷新状态" : "Reload");
        catalog.Add("web.replica.copy", zh ? "复制视图名" : "Copy view name");
        catalog.Add("web.replica.copied", zh ? "已复制视图名" : "View name copied");
        catalog.Add("web.replica.copyFailed", zh ? "请选中视图名手动复制。" : "Select the view name to copy it manually.");
        catalog.Add("web.replica.rebuild", zh ? "全量重建" : "Rebuild");
        catalog.Add("web.replica.refresh", zh ? "增量刷新" : "Refresh changes");
        catalog.Add("web.replica.publish", zh ? "发布" : "Publish");
        catalog.Add("web.replica.rollback", zh ? "回滚" : "Roll back");
        catalog.Add("web.replica.single", zh ? "新表仅建 1 个副本" : "Use one replica for the new table");
        catalog.Add("web.replica.singleRisk", zh ? "仅适用于单节点测试，数据没有冗余保护。" : "Single-node testing only. No redundancy.");
        catalog.Add("web.replica.snapshot_replication_unavailable", zh ? "Doris 可用节点不足以满足默认副本数。请检查集群。单节点测试可在「建表设置」中选择单副本后重试。" : "Too few Doris backends for the default replica count. Check the cluster. For a single-node test, select one replica under Table settings and retry.");
        catalog.Add("web.replica.one", zh ? "单副本" : "Single replica");
        catalog.Add("web.replica.options", zh ? "建表设置" : "Table settings");
        catalog.Add("web.replica.empty", zh ? "尚未构建副本" : "No replica yet");
        catalog.Add("web.replica.start", zh ? "先全量重建，再核对行数并发布。原表和同步水位保持不变。" : "Build a snapshot, review its counts, then publish it. The original table and checkpoint stay unchanged.");
        catalog.Add("web.replica.tip", zh ? "每次刷新会扫描整张源表，只传输变更。发布后，读取视图才会切换版本。" : "Each refresh scans the source and transfers only changes. The view switches when you publish.");
        catalog.Add("web.replica.versions", zh ? "版本记录" : "Versions");
        catalog.Add("web.replica.limit", zh ? "展示最近 20 个可发布版本及上一个版本。" : "Shows up to 20 publishable versions and the previous version.");
        catalog.Add("web.replica.nothing", zh ? "暂无待发布或可回滚的版本。" : "No candidate or previous version available.");
        catalog.Add("web.replica.before", zh ? "构建完成后，请核对行数及删除数量再发布。" : "Check row and delete counts before publishing.");
        catalog.Add("web.replica.preview", zh ? "核对候选版本" : "Review the candidate");
        catalog.Add("web.replica.generation", zh ? "版本号" : "Generation");
        catalog.Add("web.replica.parent", zh ? "基于版本" : "Based on");
        catalog.Add("web.replica.none", zh ? "无" : "None");
        catalog.Add("web.replica.emptyCheck", zh ? "我确认将读取视图切换为空表" : "I understand this will switch the view to an empty table");
        catalog.Add("web.replica.emptyWarning", zh ? "目标版本为 0 行。切换后，读取视图将不再返回数据。" : "The selected version is empty. The view will return no rows.");
        catalog.Add("web.replica.loading", zh ? "正在读取副本状态…" : "Loading replica status…");
        catalog.Add("web.replica.running", zh ? "正在执行{0}，可离开本页并在任务中查看进度。" : "{0} is running. You can follow it in Tasks.");
        catalog.Add("web.replica.readonly", zh ? "当前不可修改。请使用允许编辑的本机控制台。" : "Read only. Use the local console with editing enabled.");
        catalog.Add("web.replica.built", zh ? "版本 {0} 已核验，共 {1} 行，等待发布。" : "Version {0} verified with {1} rows. Ready to publish.");
        catalog.Add("web.replica.switched", zh ? "读取视图已切换至 {0}，共 {1} 行。" : "The view now points to {0} with {1} rows.");
        catalog.Add("web.replica.cancelled", zh ? "任务已取消，请刷新状态核对当前版本。" : "Task cancelled. Reload to check the active version.");
        catalog.Add("web.replica.confirmBuild", zh ? "将扫描 {0} 的全部源数据并创建独立版本。不会改动原表，也不会自动发布。" : "Scan all source rows for {0} and build a separate version. The original table and reader view will stay unchanged.");
        catalog.Add("web.replica.confirmDelta", zh ? "将扫描 {0} 的全部源数据，比较当前版本并传输变更。发布前读取视图保持不变。" : "Scan all source rows for {0}, compare with the live version and transfer changes. The view stays unchanged until publication.");
        catalog.Add("web.replica.confirmSwitch", zh ? "读取视图将从 {0} 切换到 {1}。目标版本共 {2} 行，构建时删除 {3} 行。原同步管道不变。" : "Switch the reader view from {0} to {1}? The destination has {2} rows and recorded {3} deletes when built. The original pipeline stays unchanged.");
        catalog.Add("web.replica.failed", zh ? "无法核实副本状态。请检查 Oracle 和 Doris 连接、权限与字段映射，再刷新状态。" : "Cannot verify the replica. Check Oracle and Doris connections, permissions and mappings, then reload.");
        catalog.Add("web.replica.unavailable", zh ? "本服务尚未启用独立副本。" : "Replica support is unavailable on this host.");
        catalog.Add("web.replica.snapshot_provider_unsupported", zh ? "仅支持内置 Oracle 到 Doris 的管道。请检查变换与源日志清理设置。" : "Requires built-in Oracle and Doris without transforms or source log cleanup.");
        catalog.Add("web.replica.snapshot_integer_primary_key_required", zh ? "请在源表上核实单列整数主键，并将该列纳入同步。" : "Verify a single integer primary key and include it in the projection.");
        catalog.Add("web.replica.snapshot_empty_confirmation", zh ? "请先确认目标版本为空。" : "Confirm the empty version first.");
        catalog.Add("web.replica.snapshot_stale_generation", zh ? "当前版本已变更，请刷新状态后重新核对。" : "The live version changed. Reload and review it again.");
        catalog.Add("web.replica.snapshot_approval_expired", zh ? "确认已过期或已使用，请重新核对。" : "Confirmation expired or already used. Review again.");
        catalog.Add("web.replica.snapshot_invalid_transition", zh ? "此版本已无法切换，请刷新状态。" : "This transition is no longer valid. Reload the list.");
        catalog.Add("web.replica.snapshot_busy", zh ? "另一项操作正在进行，或状态目录不可用。请稍后刷新。" : "Another operation is running or the state directory is unavailable. Reload later.");
        catalog.Add("web.replica.snapshot_check_failed", zh ? "内容核对失败。请检查读取视图和版本数据，勿重复发布。" : "Content verification failed. Check the view and data before attempting another publish.");
        catalog.Add("web.replica.snapshot_unverified_batch", zh ? "写入回执未确认，未生成可发布版本。请核查 Doris 记录。" : "Unverified batch. No candidate was issued. Review the Doris records.");
        catalog.Add("web.replica.snapshot_memory_limit", zh ? "已达到行数或内存上限，请缩小同步范围。" : "Row or memory limit reached. Reduce the scope.");
        catalog.Add("web.replica.snapshot_schema_changed", zh ? "源表结构已变化，请检查字段映射并全量重建。" : "Source schema changed. Review mappings and rebuild.");
        catalog.Add("web.replica.snapshot_receipt_missing", zh ? "找不到版本收据，请检查状态库旁的 .replicas 目录。" : "Receipt missing. Check the .replicas directory next to the state database.");
        catalog.Add("web.replica.config_version_conflict", zh ? "配置已变更，请重新加载当前管道。" : "Configuration changed. Reload the pipeline.");
        catalog.Add("web.replica.recovery_session_required", zh ? "本机会话已过期，请刷新后重新确认。" : "Local session expired. Reload and confirm again.");
        catalog.Add("web.replica.editing_disabled", zh ? "此服务已禁用编辑。" : "Editing is disabled.");
        catalog.Add("web.replica.local_editor_only", zh ? "请从本机控制台执行此操作。" : "Use the local console for this action.");
    }
}
