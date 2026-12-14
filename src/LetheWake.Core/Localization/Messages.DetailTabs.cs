namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddDetailMessages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("web.details.loading", zh ? "正在读取…" : "Loading…");
        catalog.Add("web.details.retry", zh ? "重试" : "Retry");
        catalog.Add("web.details.refresh_failed", zh ? "刷新失败，保留上次结果" : "Refresh failed. Showing the last result.");
        catalog.Add("web.details.watermark", zh ? "最新水位" : "Watermark");
        catalog.Add("web.details.sequence", zh ? "序号 {0}" : "Sequence {0}");
        catalog.Add("web.details.key_partition", zh ? "主键 / 分区列" : "Primary key / partition");
        catalog.Add("web.details.parallelism", zh ? "并发数" : "Parallelism");
        catalog.Add("web.details.read_write", zh ? "读 {0} · 写 {1}" : "{0} readers · {1} writers");
        catalog.Add("web.details.downstream", zh ? "下游宽表" : "Downstream tables");
        catalog.Add("web.details.status", zh ? "状态" : "Status");
        catalog.Add("web.details.started", zh ? "开始时间" : "Started");
        catalog.Add("web.details.mode", zh ? "模式" : "Mode");
        catalog.Add("web.details.read", zh ? "读取行数" : "Rows read");
        catalog.Add("web.details.loaded", zh ? "写入行数" : "Rows loaded");
        catalog.Add("web.details.elapsed", zh ? "耗时" : "Duration");
        catalog.Add("web.details.note", zh ? "备注" : "Notes");
        catalog.Add("web.details.action", zh ? "操作" : "Action");
        catalog.Add("web.details.result", zh ? "结果" : "Result");
        catalog.Add("web.details.no_runs", zh ? "暂无执行记录" : "No runs recorded");
        catalog.Add("web.details.no_inspections", zh ? "暂无巡检记录" : "No inspections recorded");
        catalog.Add("web.details.match", zh ? "一致" : "Matched");
        catalog.Add("web.details.mismatch", zh ? "有差异" : "Mismatch");
        catalog.Add("web.details.verify", zh ? "已补数，待复核" : "Rebuilt, awaiting verification");
        catalog.Add("web.details.historical", zh ? "历史差异" : "Past mismatch");
        catalog.Add("web.details.inspection_count", zh ? "{0} 个差异分区 · 已补数 {1} 个" : "{0} mismatched · {1} rebuilt");
        catalog.Add("web.details.partition_day", zh ? "分区日期" : "Partition date");
        catalog.Add("web.details.reason", zh ? "差异原因" : "Reason");
        catalog.Add("web.details.source_rows", zh ? "源端行数" : "Source rows");
        catalog.Add("web.details.target_rows", zh ? "目标行数" : "Target rows");
        catalog.Add("web.details.delta", zh ? "目标 − 源端" : "Target − source");
        catalog.Add("web.details.rebuild", zh ? "补数" : "Rebuild");
        catalog.Add("web.details.rebuild_day", zh ? "补数 {0} 分区" : "Rebuild partition {0}");
        catalog.Add("web.details.rebuilt_days", zh ? "已补数分区 {0}" : "Rebuilt partitions {0}");
        catalog.Add("web.details.ddl", zh ? "Doris 建表语句" : "Doris table DDL");
        catalog.Add("web.details.fingerprint", zh ? "结构指纹" : "Schema fingerprint");
        catalog.Add("web.details.column", zh ? "字段" : "Column");
        catalog.Add("web.details.native", zh ? "源类型" : "Source type");
        catalog.Add("web.details.canonical", zh ? "标准类型" : "Canonical type");
        catalog.Add("web.details.nullable", zh ? "允许空值" : "Nullable");
        catalog.Add("web.details.primary_key", zh ? "主键" : "Primary key");
        catalog.Add("web.details.yes", zh ? "是" : "Yes");
        catalog.Add("web.details.no", zh ? "否" : "No");
        catalog.Add("web.details.preview", zh ? "样本 {0} 行 · {1} 列" : "Sample of {0} rows · {1} columns");
        catalog.Add("web.details.no_data", zh ? "暂无数据" : "No data to preview");
        catalog.Add("web.details.no_wide_data", zh ? "宽表暂无数据，请检查上游同步及刷新结果。" : "No rows. Check upstream syncs and the last refresh.");
        catalog.Add("web.details.copy", zh ? "复制 SQL" : "Copy SQL");
        catalog.Add("web.details.copied", zh ? "已复制 SQL" : "SQL copied");
        catalog.Add("web.details.manual_copy", zh ? "无法自动复制，请手动复制 SQL。" : "Clipboard unavailable. Copy the SQL manually.");
        catalog.Add("web.details.mv_ddl", zh ? "Doris 异步物化视图 DDL" : "Doris async MV DDL");
        catalog.Add("web.details.script", zh ? "汇总脚本" : "SQL script");
        catalog.Add("web.details.mv", zh ? "异步物化视图" : "Async materialized view");
        catalog.Add("web.details.kind", zh ? "宽表类型" : "Type");
        catalog.Add("web.details.partition", zh ? "分区列" : "Partition column");
        catalog.Add("web.details.distribution", zh ? "分桶列" : "Distribution column");
        catalog.Add("web.details.random", zh ? "随机分桶" : "Random");
        catalog.Add("web.details.upstream", zh ? "上游表数" : "Upstream tables");
        catalog.Add("web.details.live_state", zh ? "Doris 状态" : "Doris state");
        catalog.Add("web.details.aligned", zh ? "与基表一致" : "In sync with base");
        catalog.Add("web.details.stale", zh ? "待重算" : "Refresh needed");
        catalog.Add("web.details.last_refresh", zh ? "最近刷新" : "Last refresh");
        catalog.Add("web.details.refresh_time", zh ? "刷新时间" : "Refresh time");
        catalog.Add("web.details.no_mv_status", zh ? "本次查询未找到该物化视图的状态。" : "No status returned for this materialized view.");
        catalog.Add("web.details.deploy", zh ? "部署" : "Deploy");
        catalog.Add("web.details.recreate", zh ? "重建" : "Recreate");
        catalog.Add("web.details.refresh", zh ? "请求刷新" : "Request refresh");
        catalog.Add("web.details.submitted", zh ? "已提交" : "Submitted");
        catalog.Add("web.details.execute_sql", zh ? "执行脚本" : "Run script");
    }
}
