using System.Collections.Frozen;
using System.Globalization;

namespace LetheWake.Core.Localization;

public enum AppLanguage
{
    ZhCn,
    EnUs
}

/// <summary>
/// AOT-friendly, zero-dependency localization catalog for LetheWake (zh-CN / en-US).
/// Machine-readable error codes remain language-neutral; all human-facing output is resolved here.
/// </summary>
public static partial class Messages
{
    private static readonly FrozenDictionary<string, string> s_zhCn = BuildCatalog(true, new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cli.banner"] = "LetheWake - 零 JVM 数据高速摆渡与巡检自愈引擎",
        ["cli.compiled_targets"] = "已编译目标: 源端=[{0}], 目标=[Doris], 状态库=[Sqlite]",
        ["cli.usage"] = """
            用法:
              lethewake check     --config <路径> [--lang zh-CN|en-US]
              lethewake describe  --config <路径> [--table <表名>] [--ddl] [--lang zh-CN|en-US]
              lethewake preview   --config <路径> [--table <表名>] [--limit 20] [--lang zh-CN|en-US]
              lethewake sync-full --config <路径> [--table <表名>] [--diagnostics-out <路径>] [--lang zh-CN|en-US]
              lethewake sync-inc  --config <路径> [--table <表名>] [--diagnostics-out <路径>] [--lang zh-CN|en-US]
              lethewake inspect   --config <路径> [--table <表名>] [--heal | --no-heal] [--diagnostics-out <路径>] [--lang zh-CN|en-US]
              lethewake daemon    --config <路径> [--table <表名>] [--interval-seconds 60] [--inspect-minutes 30] [--lang zh-CN|en-US]
              lethewake preflight   --config <路径> [--table <表名>] [--op full|inc|scheduled|inspect|heal|rebuild|create-target] [--json] [--lang zh-CN|en-US]
              lethewake mapping     inspect|preview|apply --config <路径> --table <表名> [--json] [--lang zh-CN|en-US]
              lethewake recovery    list|detail|recheck|preview|audit --config <路径> [--table <表名>] [--label <标签>] [--json] [--lang zh-CN|en-US]
              lethewake diagnostics summary|export --config <路径> [--table <表名>] [--preview] [--out <路径>] [--input <路径>] [--json] [--lang zh-CN|en-US]

            退出码: 0 = 成功, 1 = 执行失败, 2 = 参数或配置错误, 130 = 已取消
            """,
        ["cli.none"] = "无",
        ["cli.unknown_command"] = "[LetheWake] 未知命令: {0}",
        ["cli.config_not_found"] = "[LetheWake] 未找到配置文件: {0}",
        ["cli.config_invalid"] = "无法解析 LetheWake 配置文件。",
        ["cli.no_tables"] = "[LetheWake] 未匹配到任何表配置 (筛选='{0}')。",
        ["cli.cancelled"] = "[LetheWake] 操作已取消。",
        ["cli.fatal_error"] = "[LetheWake] 发生未处理致命异常: {0}",

        ["check.source_missing_adapter"] = "[失败] 源端 '{0}' ({1}): 当前 target 发行包未包含该数据库适配器。",
        ["check.source_ok"] = "[正常] 源端 '{0}' ({1}) 连通成功。",
        ["check.source_fail"] = "[失败] 源端 '{0}' ({1}): {2}",
        ["check.doris_ok"] = "[正常] Doris '{0}:{1}/{2}' 连通成功。",
        ["check.doris_fail"] = "[失败] Doris: {0}",

        ["describe.ok"] = "[正常] {0} ({1}.{2}) | 列数={3} | 结构指纹={4}",
        ["describe.fail"] = "[失败] 探测表结构 {0}: {1}",

        ["preview.ok"] = "[正常] 预览 {0}: 样本行数={1}, 列数={2}, 结构指纹={3}",
        ["preview.columns"] = "  列清单: {0}",
        ["preview.fail"] = "[失败] 预览 {0}: {1}",

        ["sync.starting"] = "[LetheWake] 开始执行 {0} 同步: '{1}' -> Doris.{2} ...",
        ["sync.ok"] = "[正常] {0}: 读取={1}, 写入={2}, 批次={3}, 字节={4}, 耗时={5}s",
        ["sync.fail"] = "[失败] {0}: {1}",
        ["sync.mode.Full"] = "全量",
        ["sync.mode.Incremental"] = "增量",
        ["sync.mode.PartitionRebuild"] = "分区重刷",

        ["inspect.starting"] = "[LetheWake] 正在巡检 '{0}' ...",
        ["inspect.ok"] = "[正常] 巡检 {0} [{1}..{2}]: 差异分区={3}, 已自愈={4}",
        ["inspect.diff_line"] = "  - {0} [{1}] 源端行数={2}, 目标行数={3}, 源端校验和={4}, 目标校验和={5}",
        ["inspect.fail"] = "[失败] 巡检 {0}: {1}",

        ["diff.RowCountMismatch"] = "行数不一致",
        ["diff.ChecksumMismatch"] = "校验和不一致",
        ["diff.HashChecksumMismatch"] = "内容哈希不一致",
        ["diff.MissingInTarget"] = "目标分区缺失",
        ["diff.ExtraInTarget"] = "目标存在多余分区",

        ["alert.sync_failed.title"] = "LetheWake 同步失败: {0}",
        ["alert.sync_failed.body"] = "模式={0} | 错误={1}",
        ["alert.inspect_mismatch.title"] = "LetheWake 巡检发现分区差异: {0}",
        ["alert.inspect_mismatch.body"] = "区间={0}..{1} | 差异分区={2} | 已自愈={3}",
        ["alert.inspect_failed.title"] = "LetheWake 巡检执行失败: {0}",
        ["alert.inspect_failed.body"] = "错误={0}",
        ["alert.watchdog_unhealthy.title"] = "LetheWake 主进程异常告警 [{0}] (第 {1} 次)",
        ["alert.watchdog_unhealthy.body"] = "状态={0} | 详情={1} | 首次发现={2}",
        ["alert.watchdog_recovered.title"] = "LetheWake 主进程已恢复正常 [{0}]",
        ["alert.watchdog_recovered.body"] = "详情={0}",
        ["alert.watchdog_crash.title"] = "LetheWake 主进程崩溃退出 [{0}]",
        ["alert.watchdog_crash.body"] = "服务={0} | 原因={1}\n近期日志:\n{2}",

        ["watchdog.banner"] = "LetheWake Watchdog - 独立进程外看门狗与崩溃告警模块",
        ["watchdog.usage"] = """
            用法:
              lethewake-watchdog check        --config <路径> [--lang zh-CN|en-US]
              lethewake-watchdog daemon       --config <路径> [--interval-seconds 60] [--lang zh-CN|en-US]
              lethewake-watchdog notify-crash --config <路径> [--unit lethewake.service] [--reason <原因>] [--log-tail-lines 30] [--lang zh-CN|en-US]

            退出码: 0 = 健康/已通知, 1 = 主进程异常, 2 = 参数或配置错误, 130 = 已取消
            """,
        ["watchdog.ok"] = "[Watchdog 正常] {0}",
        ["watchdog.unhealthy"] = "[Watchdog 告警] 状态={0} | 第{1}次通知={2} | {3}",
        ["watchdog.recovered"] = "[Watchdog 恢复] 主进程已恢复正常: {0}",
        ["watchdog.daemon_started"] = "[Watchdog] 独立看门狗已启动: 巡检周期={0}秒, 复报间隔={1}秒, 心跳文件={2}",
        ["watchdog.daemon_stopped"] = "[Watchdog] 独立看门狗已优雅退出。",
        ["watchdog.crash_sent"] = "[Watchdog] 已发送主进程崩溃告警 (服务={0})。",

        ["web.title"] = "LetheWake 运维控制台",
        ["web.subtitle"] = "零 JVM 高速数据同步 · Doris 4.x 宽表联动 · 分区巡检自愈",
        ["web.nav.overview"] = "运行总览",
        ["web.nav.pipelines"] = "同步管道",
        ["web.nav.history"] = "同步与巡检历史",
        ["web.nav.logs"] = "实时日志与看门狗",
        ["web.nav.config"] = "系统配置",
        ["web.kpi.tables"] = "配置同步表",
        ["web.kpi.synced_rows"] = "近期写入行数",
        ["web.kpi.failures"] = "同步失败次数",
        ["web.kpi.mismatches"] = "巡检差异 / 已自愈",
        ["web.daemon.healthy"] = "主同步守护进程运行正常",
        ["web.daemon.missing"] = "未检测到主进程心跳",
        ["web.daemon.crashed"] = "主同步进程异常崩溃",
        ["web.daemon.exited"] = "主同步进程已退出",
        ["web.daemon.stale"] = "主同步进程心跳超时（可能假死）",
        ["web.daemon.failing"] = "主同步进程连续报错",
        ["web.daemon.missing_hint"] = "如果尚未启动后台 daemon 服务，可在终端运行 lethewake daemon 或在「同步管道」手工触发任务。",
        ["web.guide.title"] = "首次上线一张表只需 4 步",
        ["web.guide.s1"] = "① 检测源库与 Doris 连通",
        ["web.guide.s2"] = "② 查结构并复制 Doris 建表 DDL",
        ["web.guide.s3"] = "③ 样本预览核对字段",
        ["web.guide.s4"] = "④ 全量初始化并开启定时巡检自愈",
        ["web.btn.refresh"] = "刷新",
        ["web.btn.check_conn"] = "检测全部连通性",
        ["web.btn.test_alert"] = "发送测试告警",
        ["web.btn.watchdog_check"] = "立即执行 Watchdog 检查",
        ["web.btn.add_table"] = "新增同步表",
        ["web.btn.batch_inc"] = "全库增量同步",
        ["web.btn.batch_inspect"] = "全库只读巡检",
        ["web.btn.sync_inc"] = "增量同步",
        ["web.btn.sync_full"] = "全量同步",
        ["web.btn.inspect_readonly"] = "只读巡检（不改数据）",
        ["web.btn.inspect_heal"] = "巡检并自愈",
        ["web.btn.heal_day"] = "单分区原子补数",
        ["web.btn.refresh_mv"] = "刷新下游物化视图",
        ["web.btn.ddl"] = "查看结构与 DDL",
        ["web.btn.preview"] = "数据样本预览",
        ["web.btn.edit"] = "编辑表配置",
        ["web.btn.delete"] = "删除表配置",
        ["web.btn.more"] = "更多操作",
        ["web.btn.copy_sql"] = "一键复制 SQL",
        ["web.btn.download_sql"] = "下载 .sql",
        ["web.btn.cancel_task"] = "取消任务",
        ["web.btn.save"] = "保存配置",
        ["web.btn.cancel"] = "取消",
        ["web.btn.confirm"] = "确认执行",
        ["web.col.table"] = "同步表",
        ["web.col.route"] = "源库 → Doris 目标表",
        ["web.col.strategy"] = "增量策略 / 下游宽表",
        ["web.col.watermark"] = "最新水位 / 状态",
        ["web.col.actions"] = "操作",
        ["web.status.ok"] = "正常",
        ["web.status.fail"] = "失败",
        ["web.status.never"] = "尚未同步",
        ["web.status.running"] = "执行中",
        ["web.status.cancelled"] = "已取消",
        ["web.tasks.title"] = "后台任务中心",
        ["web.tasks.empty"] = "当前没有正在运行或近期执行的后台任务。",
        ["web.confirm.full.title"] = "高危操作：确认执行全量同步",
        ["web.confirm.full.desc"] = "全量同步将扫描整张源表并覆盖写入 Doris。千万级大表可能增加源库 I/O 压力，请确认在低峰期或只读备库上执行。",
        ["web.heal.title"] = "单分区一键原子补数",
        ["web.heal.desc"] = "系统将在 Doris 中创建临时分区、重抽指定日期源数据并执行 REPLACE PARTITION 原子替换，期间查询零中断且彻底清除僵尸脏行。",
        ["web.heal.date_label"] = "选择需要重刷的分区日期",
        ["web.empty.tables"] = "还没有配置同步表，点击右上角「新增同步表」即可开始。",
        ["web.empty.history"] = "暂无执行记录。你可以在「同步管道」手工触发一次同步或巡检。",
        ["web.empty.logs"] = "当前日志文件为空（或未配置 Logging.LogDirectory）。",

        ["daemon.started"] = "[LetheWake] 守护进程已启动: 表数量={0}, 增量周期={1}秒, 巡检周期={2}分钟。按 Ctrl+C 停止。",
        ["daemon.stopped"] = "[LetheWake] 守护进程已优雅退出。"
    });

    private static readonly FrozenDictionary<string, string> s_enUs = BuildCatalog(false, new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cli.banner"] = "LetheWake - Zero-JVM Sync & Inspection Engine",
        ["cli.compiled_targets"] = "Compiled targets: Sources=[{0}], Sink=[Doris], Storage=[Sqlite]",
        ["cli.usage"] = """
            Usage:
              lethewake check     --config <path> [--lang zh-CN|en-US]
              lethewake describe  --config <path> [--table <name>] [--ddl] [--lang zh-CN|en-US]
              lethewake preview   --config <path> [--table <name>] [--limit 20] [--lang zh-CN|en-US]
              lethewake sync-full --config <path> [--table <name>] [--diagnostics-out <path>] [--lang zh-CN|en-US]
              lethewake sync-inc  --config <path> [--table <name>] [--diagnostics-out <path>] [--lang zh-CN|en-US]
              lethewake inspect   --config <path> [--table <name>] [--heal | --no-heal] [--diagnostics-out <path>] [--lang zh-CN|en-US]
              lethewake daemon    --config <path> [--table <name>] [--interval-seconds 60] [--inspect-minutes 30] [--lang zh-CN|en-US]
              lethewake preflight   --config <path> [--table <name>] [--op full|inc|scheduled|inspect|heal|rebuild|create-target] [--json] [--lang zh-CN|en-US]
              lethewake mapping     inspect|preview|apply --config <path> --table <name> [--json] [--lang zh-CN|en-US]
              lethewake recovery    list|detail|recheck|preview|audit --config <path> [--table <name>] [--label <label>] [--json] [--lang zh-CN|en-US]
              lethewake diagnostics summary|export --config <path> [--table <name>] [--preview] [--out <path>] [--input <path>] [--json] [--lang zh-CN|en-US]

            Exit codes: 0 = success, 1 = failed, 2 = invalid args/config, 130 = cancelled
            """,
        ["cli.none"] = "None",
        ["cli.unknown_command"] = "[LetheWake] Unknown command: {0}",
        ["cli.config_not_found"] = "[LetheWake] Config file not found: {0}",
        ["cli.config_invalid"] = "Failed to deserialize LetheWake configuration.",
        ["cli.no_tables"] = "[LetheWake] No matching tables found (filter='{0}').",
        ["cli.cancelled"] = "[LetheWake] Operation cancelled.",
        ["cli.fatal_error"] = "[LetheWake] Unhandled fatal error: {0}",

        ["check.source_missing_adapter"] = "[FAIL] Source '{0}' ({1}): adapter is not included in this target build.",
        ["check.source_ok"] = "[OK] Source '{0}' ({1}) connected.",
        ["check.source_fail"] = "[FAIL] Source '{0}' ({1}): {2}",
        ["check.doris_ok"] = "[OK] Doris '{0}:{1}/{2}' connected.",
        ["check.doris_fail"] = "[FAIL] Doris: {0}",

        ["describe.ok"] = "[OK] {0} ({1}.{2}) | columns={3} | fingerprint={4}",
        ["describe.fail"] = "[FAIL] Describe {0}: {1}",

        ["preview.ok"] = "[OK] Preview {0}: rows={1}, columns={2}, fingerprint={3}",
        ["preview.columns"] = "  Columns: {0}",
        ["preview.fail"] = "[FAIL] Preview {0}: {1}",

        ["sync.starting"] = "[LetheWake] Starting {0} sync for '{1}' -> Doris.{2} ...",
        ["sync.ok"] = "[OK] {0}: read={1}, loaded={2}, batches={3}, bytes={4}, elapsed={5}s",
        ["sync.fail"] = "[FAIL] {0}: {1}",
        ["sync.mode.Full"] = "Full",
        ["sync.mode.Incremental"] = "Incremental",
        ["sync.mode.PartitionRebuild"] = "PartitionRebuild",

        ["inspect.starting"] = "[LetheWake] Inspecting '{0}' ...",
        ["inspect.ok"] = "[OK] Inspect {0} [{1}..{2}]: mismatches={3}, healed={4}",
        ["inspect.diff_line"] = "  - {0} [{1}] srcRows={2}, dstRows={3}, srcSum={4}, dstSum={5}",
        ["inspect.fail"] = "[FAIL] Inspect {0}: {1}",

        ["diff.RowCountMismatch"] = "RowCountMismatch",
        ["diff.ChecksumMismatch"] = "ChecksumMismatch",
        ["diff.HashChecksumMismatch"] = "HashChecksumMismatch",
        ["diff.MissingInTarget"] = "MissingInTarget",
        ["diff.ExtraInTarget"] = "ExtraInTarget",

        ["alert.sync_failed.title"] = "LetheWake Sync Failed: {0}",
        ["alert.sync_failed.body"] = "Mode={0} | Error={1}",
        ["alert.inspect_mismatch.title"] = "LetheWake Inspection Mismatch: {0}",
        ["alert.inspect_mismatch.body"] = "Window={0}..{1} | Mismatches={2} | Healed={3}",
        ["alert.inspect_failed.title"] = "LetheWake Inspection Failed: {0}",
        ["alert.inspect_failed.body"] = "Error={0}",
        ["alert.watchdog_unhealthy.title"] = "LetheWake Main Process Alert [{0}] (#{1})",
        ["alert.watchdog_unhealthy.body"] = "Status={0} | Detail={1} | FirstDetected={2}",
        ["alert.watchdog_recovered.title"] = "LetheWake Main Process Recovered [{0}]",
        ["alert.watchdog_recovered.body"] = "Detail={0}",
        ["alert.watchdog_crash.title"] = "LetheWake Main Process Crashed [{0}]",
        ["alert.watchdog_crash.body"] = "Unit={0} | Reason={1}\nRecent Logs:\n{2}",

        ["watchdog.banner"] = "LetheWake Watchdog - Decoupled Out-of-Process Watchdog & Crash Notifier",
        ["watchdog.usage"] = """
            Usage:
              lethewake-watchdog check        --config <path> [--lang zh-CN|en-US]
              lethewake-watchdog daemon       --config <path> [--interval-seconds 60] [--lang zh-CN|en-US]
              lethewake-watchdog notify-crash --config <path> [--unit lethewake.service] [--reason <reason>] [--log-tail-lines 30] [--lang zh-CN|en-US]

            Exit codes: 0 = healthy/notified, 1 = unhealthy, 2 = invalid args/config, 130 = cancelled
            """,
        ["watchdog.ok"] = "[Watchdog OK] {0}",
        ["watchdog.unhealthy"] = "[Watchdog ALERT] Status={0} | Alert#{1} sent={2} | {3}",
        ["watchdog.recovered"] = "[Watchdog RECOVERED] Main process is healthy again: {0}",
        ["watchdog.daemon_started"] = "[Watchdog] Out-of-process watchdog started. checkEvery={0}s, repeatAlertEvery={1}s, heartbeat={2}",
        ["watchdog.daemon_stopped"] = "[Watchdog] Out-of-process watchdog stopped gracefully.",
        ["watchdog.crash_sent"] = "[Watchdog] Crash alert sent (unit={0}).",

        ["web.title"] = "LetheWake Operations Console",
        ["web.subtitle"] = "Zero-JVM High-Throughput Sync · Doris 4.x MV Orchestration · Partition Self-Healing",
        ["web.nav.overview"] = "Overview",
        ["web.nav.pipelines"] = "Sync Pipelines",
        ["web.nav.history"] = "Run & Inspect History",
        ["web.nav.logs"] = "Logs & Watchdog",
        ["web.nav.config"] = "Configuration",
        ["web.kpi.tables"] = "Configured Tables",
        ["web.kpi.synced_rows"] = "Recent Loaded Rows",
        ["web.kpi.failures"] = "Sync Failures",
        ["web.kpi.mismatches"] = "Diffs / Auto-Healed",
        ["web.daemon.healthy"] = "Sync Daemon Healthy",
        ["web.daemon.missing"] = "No Daemon Heartbeat Detected",
        ["web.daemon.crashed"] = "Sync Daemon Crashed",
        ["web.daemon.exited"] = "Sync Daemon Exited",
        ["web.daemon.stale"] = "Daemon Heartbeat Stale",
        ["web.daemon.failing"] = "Daemon Failing Continuously",
        ["web.daemon.missing_hint"] = "If the background daemon is not running yet, start `lethewake daemon` or run jobs manually from Sync Pipelines.",
        ["web.guide.title"] = "4 Steps to Onboard a Table",
        ["web.guide.s1"] = "1. Test DB & Doris Connectivity",
        ["web.guide.s2"] = "2. Inspect Schema & Copy Doris DDL",
        ["web.guide.s3"] = "3. Preview Sample Rows",
        ["web.guide.s4"] = "4. Full Init & Enable Auto-Healing",
        ["web.btn.refresh"] = "Refresh",
        ["web.btn.check_conn"] = "Test All Connections",
        ["web.btn.test_alert"] = "Send Test Alert",
        ["web.btn.watchdog_check"] = "Run Watchdog Check",
        ["web.btn.add_table"] = "Add Table",
        ["web.btn.batch_inc"] = "Sync All (Inc)",
        ["web.btn.batch_inspect"] = "Inspect All (Read-Only)",
        ["web.btn.sync_inc"] = "Inc Sync",
        ["web.btn.sync_full"] = "Full Sync",
        ["web.btn.inspect_readonly"] = "Read-Only Inspect",
        ["web.btn.inspect_heal"] = "Inspect & Heal",
        ["web.btn.heal_day"] = "Rebuild Partition",
        ["web.btn.refresh_mv"] = "Refresh Downstream MVs",
        ["web.btn.ddl"] = "Schema & Doris DDL",
        ["web.btn.preview"] = "Data Preview",
        ["web.btn.edit"] = "Edit Table Config",
        ["web.btn.delete"] = "Delete Table",
        ["web.btn.more"] = "More",
        ["web.btn.copy_sql"] = "Copy SQL",
        ["web.btn.download_sql"] = "Download .sql",
        ["web.btn.cancel_task"] = "Cancel",
        ["web.btn.save"] = "Save Config",
        ["web.btn.cancel"] = "Cancel",
        ["web.btn.confirm"] = "Confirm",
        ["web.col.table"] = "Table",
        ["web.col.route"] = "Source → Doris Target",
        ["web.col.strategy"] = "Strategy / Downstream MVs",
        ["web.col.watermark"] = "Watermark / Status",
        ["web.col.actions"] = "Actions",
        ["web.status.ok"] = "OK",
        ["web.status.fail"] = "Failed",
        ["web.status.never"] = "Never synced",
        ["web.status.running"] = "Running",
        ["web.status.cancelled"] = "Cancelled",
        ["web.tasks.title"] = "Background Tasks",
        ["web.tasks.empty"] = "No active or recent background tasks.",
        ["web.confirm.full.title"] = "Confirm Full Sync (High Impact)",
        ["web.confirm.full.desc"] = "Full sync scans the entire source table and writes into Doris. For multi-million-row tables, ensure you run on a read replica or off-peak window.",
        ["web.heal.title"] = "Atomic Single-Partition Rebuild",
        ["web.heal.desc"] = "Creates a temporary Doris partition, reloads the selected day from source, and atomically swaps via REPLACE PARTITION with zero read downtime.",
        ["web.heal.date_label"] = "Select partition date to rebuild",
        ["web.empty.tables"] = "No sync tables configured yet. Click 'Add Table' to create one.",
        ["web.empty.history"] = "No execution history yet. Trigger a sync or inspection from Sync Pipelines.",
        ["web.empty.logs"] = "Log file is currently empty (or Logging.LogDirectory is not set).",

        ["daemon.started"] = "[LetheWake] Daemon started. tables={0}, incrementalEvery={1}s, inspectEvery={2}m. Press Ctrl+C to stop.",
        ["daemon.stopped"] = "[LetheWake] Daemon stopped gracefully."
    });

    private static FrozenDictionary<string, string> BuildCatalog(bool zh, Dictionary<string, string> catalog)
    {
        AddConsoleMessages(catalog, zh);
        AddHostMessages(catalog, zh);
        AddPluginWebMessages(catalog, zh);
        AddConnectionsUxMessages(catalog, zh);
        AddDatabaseEditorMessages(catalog, zh);
        AddWorkspaceMessages(catalog, zh);
        AddEditorUxMessages(catalog, zh);
        AddFlowMessages(catalog, zh);
        AddPluginCommands(catalog, zh);
        AddCatalogMessages(catalog, zh);
        AddEditorMessages(catalog, zh);
        AddOperationsMessages(catalog, zh);
        AddDetailMessages(catalog, zh);
        AddW1ErrorMessages(catalog, zh);
        AddPreflightMessages(catalog, zh);
        AddW301Messages(catalog, zh);
        AddW302Messages(catalog, zh);
        AddW303Messages(catalog, zh);
        AddReplicaMessages(catalog, zh);
        AddAuditMessages(catalog, zh);
        AddW304Messages(catalog, zh);
        AddW305Messages(catalog, zh);
        AddW306Messages(catalog, zh);
        AddW307Messages(catalog, zh);
        AddW3Fix0107Messages(catalog, zh);
        AddW3Fix0105Messages(catalog, zh);
        AddW3Fix0106Messages(catalog, zh);
        AddW3Fix0102Messages(catalog, zh);
        return catalog.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // W3 per-package message hooks. They deliberately have no accessibility modifier so an
    // unimplemented package hook is removed by the compiler (zero conflict, zero cost).
    static partial void AddW301Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW302Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW303Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW304Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW305Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW306Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW307Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW3Fix0107Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW3Fix0105Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW3Fix0106Messages(Dictionary<string, string> catalog, bool zh);
    static partial void AddW3Fix0102Messages(Dictionary<string, string> catalog, bool zh);

    public static IReadOnlyDictionary<string, string> GetCatalog(AppLanguage language) =>
        language == AppLanguage.ZhCn ? s_zhCn : s_enUs;

    /// <summary>
    /// Resolves effective language in priority order: CLI flag -> config -> LETHEWAKE_LANG env -> OS UI culture.
    /// </summary>
    public static AppLanguage Resolve(string? cliLang, string? configLang = null, string? envLang = null, CultureInfo? osCulture = null)
    {
        var raw = FirstNonEmpty(cliLang, configLang, envLang ?? Environment.GetEnvironmentVariable("LETHEWAKE_LANG"));
        if (raw is not null)
        {
            if (raw.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return AppLanguage.ZhCn;
            }

            if (raw.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                return AppLanguage.EnUs;
            }
        }

        var culture = osCulture ?? CultureInfo.CurrentUICulture;
        return culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.ZhCn
            : AppLanguage.EnUs;
    }

    public static string Get(AppLanguage language, string key)
    {
        var catalog = GetCatalog(language);
        if (catalog.TryGetValue(key, out var value))
        {
            return value;
        }

        return s_enUs.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string Format(AppLanguage language, string key, params object?[] args)
    {
        var template = Get(language, key);
        return args.Length == 0
            ? template
            : string.Format(CultureInfo.InvariantCulture, template, args);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}
