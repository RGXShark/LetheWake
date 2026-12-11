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
public static class Messages
{
    private static readonly FrozenDictionary<string, string> s_zhCn = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cli.banner"] = "LetheWake - 零 JVM 数据高速摆渡与巡检自愈引擎",
        ["cli.compiled_targets"] = "已编译目标: 源端=[{0}], 目标=[Doris], 状态库=[Sqlite]",
        ["cli.usage"] = """
            用法:
              lethewake check     --config <路径> [--lang zh-CN|en-US]
              lethewake describe  --config <路径> [--table <表名>] [--ddl] [--lang zh-CN|en-US]
              lethewake preview   --config <路径> [--table <表名>] [--limit 20] [--lang zh-CN|en-US]
              lethewake sync-full --config <路径> [--table <表名>] [--lang zh-CN|en-US]
              lethewake sync-inc  --config <路径> [--table <表名>] [--lang zh-CN|en-US]
              lethewake inspect   --config <路径> [--table <表名>] [--heal | --no-heal] [--lang zh-CN|en-US]
              lethewake daemon    --config <路径> [--table <表名>] [--interval-seconds 60] [--inspect-minutes 30] [--lang zh-CN|en-US]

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
        ["web.subtitle"] = "零 JVM 高速数据摆渡 · 分区巡检与原子自愈",
        ["web.kpi.tables"] = "配置表数",
        ["web.kpi.synced_rows"] = "近期写入行数",
        ["web.kpi.mismatches"] = "近期巡检差异",
        ["web.kpi.healed"] = "自动自愈分区",
        ["web.section.tables"] = "同步表清单",
        ["web.section.sync_history"] = "同步执行记录",
        ["web.section.inspect_history"] = "分区巡检与自愈记录",
        ["web.btn.refresh"] = "刷新状态",
        ["web.btn.sync_inc"] = "增量同步",
        ["web.btn.sync_full"] = "全量同步",
        ["web.btn.inspect"] = "巡检",
        ["web.btn.inspect_heal"] = "巡检并自愈",
        ["web.btn.heal_day"] = "单分区补数",
        ["web.btn.ddl"] = "查看 DDL",
        ["web.btn.preview"] = "样本预览",
        ["web.col.table"] = "表名",
        ["web.col.route"] = "同步链路",
        ["web.col.strategy"] = "增量策略",
        ["web.col.watermark"] = "最新水位",
        ["web.col.actions"] = "操作",
        ["web.status.ok"] = "正常",
        ["web.status.fail"] = "失败",
        ["web.prompt.heal_day"] = "请输入要原子重刷的分区日期 (YYYY-MM-DD):",

        ["daemon.started"] = "[LetheWake] 守护进程已启动: 表数量={0}, 增量周期={1}秒, 巡检周期={2}分钟。按 Ctrl+C 停止。",
        ["daemon.stopped"] = "[LetheWake] 守护进程已优雅退出。"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> s_enUs = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cli.banner"] = "LetheWake - Zero-JVM Sync & Inspection Engine",
        ["cli.compiled_targets"] = "Compiled targets: Sources=[{0}], Sink=[Doris], Storage=[Sqlite]",
        ["cli.usage"] = """
            Usage:
              lethewake check     --config <path> [--lang zh-CN|en-US]
              lethewake describe  --config <path> [--table <name>] [--ddl] [--lang zh-CN|en-US]
              lethewake preview   --config <path> [--table <name>] [--limit 20] [--lang zh-CN|en-US]
              lethewake sync-full --config <path> [--table <name>] [--lang zh-CN|en-US]
              lethewake sync-inc  --config <path> [--table <name>] [--lang zh-CN|en-US]
              lethewake inspect   --config <path> [--table <name>] [--heal | --no-heal] [--lang zh-CN|en-US]
              lethewake daemon    --config <path> [--table <name>] [--interval-seconds 60] [--inspect-minutes 30] [--lang zh-CN|en-US]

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
        ["web.subtitle"] = "Zero-JVM High-Throughput Sync · Partition Inspection & Atomic Healing",
        ["web.kpi.tables"] = "Configured Tables",
        ["web.kpi.synced_rows"] = "Recent Loaded Rows",
        ["web.kpi.mismatches"] = "Recent Mismatches",
        ["web.kpi.healed"] = "Auto-Healed Partitions",
        ["web.section.tables"] = "Table Pipelines",
        ["web.section.sync_history"] = "Sync Run History",
        ["web.section.inspect_history"] = "Inspection & Self-Healing History",
        ["web.btn.refresh"] = "Refresh",
        ["web.btn.sync_inc"] = "Incremental",
        ["web.btn.sync_full"] = "Full Sync",
        ["web.btn.inspect"] = "Inspect",
        ["web.btn.inspect_heal"] = "Inspect & Heal",
        ["web.btn.heal_day"] = "Heal Day",
        ["web.btn.ddl"] = "Doris DDL",
        ["web.btn.preview"] = "Preview",
        ["web.col.table"] = "Table",
        ["web.col.route"] = "Pipeline",
        ["web.col.strategy"] = "Strategy",
        ["web.col.watermark"] = "Watermark",
        ["web.col.actions"] = "Actions",
        ["web.status.ok"] = "OK",
        ["web.status.fail"] = "FAIL",
        ["web.prompt.heal_day"] = "Enter partition date to atomically rebuild (YYYY-MM-DD):",

        ["daemon.started"] = "[LetheWake] Daemon started. tables={0}, incrementalEvery={1}s, inspectEvery={2}m. Press Ctrl+C to stop.",
        ["daemon.stopped"] = "[LetheWake] Daemon stopped gracefully."
    }.ToFrozenDictionary(StringComparer.Ordinal);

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
