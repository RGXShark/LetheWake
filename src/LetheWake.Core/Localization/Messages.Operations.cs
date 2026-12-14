namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddOperationsMessages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("web.ops.taskCount", zh ? "最近 {0} 项 · 执行中 {1} 项" : "{0} recent · {1} running");
        catalog.Add("web.ops.completed", zh ? "已完成" : "Completed");
        catalog.Add("web.ops.cancelling", zh ? "取消中" : "Cancelling");
        catalog.Add("web.ops.cancelRequested", zh ? "已请求取消任务" : "Cancellation requested");
        catalog.Add("web.ops.wideRun", zh ? "执行宽表任务" : "Run wide table");
        catalog.Add("web.ops.wideDeploy", zh ? "部署宽表" : "Deploy wide table");
        catalog.Add("web.ops.wideRecreate", zh ? "重建宽表" : "Recreate wide table");
        catalog.Add("web.ops.unknown", zh ? "状态未知" : "Unknown status");
        catalog.Add("web.ops.heartbeat", zh ? "最近心跳 {0}" : "Last heartbeat {0}");
        catalog.Add("web.ops.check", zh ? "检查心跳" : "Check heartbeat");
        catalog.Add("web.ops.alertSent", zh ? "测试告警已发送至 {0}" : "Test alert sent to {0}");
        catalog.Add("web.ops.main", zh ? "主进程" : "Daemon");
        catalog.Add("web.ops.watchdog", zh ? "看门狗" : "Watchdog");
        catalog.Add("web.ops.web", zh ? "Web 控制台" : "Web");
        catalog.Add("web.ops.logSource", zh ? "日志来源" : "Log source");
        catalog.Add("web.ops.logLevel", zh ? "日志级别" : "Log level");
        catalog.Add("web.ops.all", zh ? "全部" : "All");
        catalog.Add("web.ops.errors", zh ? "错误" : "Errors");
        catalog.Add("web.ops.search", zh ? "搜索最近 250 行" : "Search the last 250 lines");
        catalog.Add("web.ops.lines", zh ? "日志内容" : "Log output");
        catalog.Add("web.ops.latest", zh ? "跳到最新" : "Jump to latest");
        catalog.Add("web.ops.loading", zh ? "读取日志中…" : "Loading logs…");
        catalog.Add("web.ops.logCount", zh ? "显示 {0} 行" : "{0} lines shown");
        catalog.Add("web.ops.noMatches", zh ? "最近 250 行内没有匹配的日志" : "No matches in the last 250 lines");
        catalog.Add("web.ops.logError", zh ? "日志读取失败 · {0}" : "Log request failed · {0}");
        catalog.Add("web.ops.unavailable", zh ? "暂时无法读取配置" : "Configuration unavailable");
        catalog.Add("web.ops.auth", zh ? "凭据来源" : "Credentials");
        catalog.Add("web.ops.connection", zh ? "连接摘要" : "Connection summary");
        catalog.Add("web.ops.queryTimeout", zh ? "查询超时" : "Query timeout");
        catalog.Add("web.ops.masked", zh ? "内联配置（已隐藏）" : "Inline (masked)");
        catalog.Add("web.ops.notSet", zh ? "未设置" : "Not set");
        catalog.Add("web.ops.enabled", zh ? "已启用" : "Enabled");
        catalog.Add("web.ops.disabled", zh ? "已停用" : "Disabled");
        catalog.Add("web.ops.seconds", zh ? "{0} 秒" : "{0} s");
        catalog.Add("web.ops.days", zh ? "{0} 天" : "{0} days");
        catalog.Add("web.ops.doris", zh ? "目标端 · Apache Doris" : "Destination · Apache Doris");
        catalog.Add("web.ops.database", zh ? "目标库" : "Database");
        catalog.Add("web.ops.fe", zh ? "FE 地址" : "FE endpoints");
        catalog.Add("web.ops.be", zh ? "BE 地址" : "BE endpoints");
        catalog.Add("web.ops.direct", zh ? "直连 BE" : "Direct to BE");
        catalog.Add("web.ops.query", zh ? "查询地址" : "Query endpoint");
        catalog.Add("web.ops.compression", zh ? "压缩方式" : "Compression");
        catalog.Add("web.ops.timeout", zh ? "HTTP 超时配置" : "HTTP timeout setting");
        catalog.Add("web.ops.password", zh ? "密码来源" : "Password source");
        catalog.Add("web.ops.inspection", zh ? "分区巡检" : "Partition checks");
        catalog.Add("web.ops.window", zh ? "巡检范围" : "Inspection window");
        catalog.Add("web.ops.autoHeal", zh ? "发现差异自动修复" : "Auto-heal mismatches");
        catalog.Add("web.ops.refreshMv", zh ? "修复后刷新宽表" : "Refresh after repair");
        catalog.Add("web.ops.alerts", zh ? "看门狗与告警" : "Watchdog and alerts");
        catalog.Add("web.ops.channel", zh ? "告警通道" : "Alert channel");
        catalog.Add("web.ops.webhook", zh ? "Webhook 来源" : "Webhook source");
        catalog.Add("web.ops.stale", zh ? "心跳超时" : "Heartbeat timeout");
        catalog.Add("web.ops.repeat", zh ? "重复告警间隔" : "Repeat interval");
        catalog.Add("web.ops.recovery", zh ? "恢复时通知" : "Recovery notifications");
    }
}
