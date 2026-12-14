namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddEditorMessages(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("web.editor.newTable", zh ? "新增管道" : "New pipeline");
        catalog.Add("web.editor.editTable", zh ? "编辑管道" : "Edit pipeline");
        catalog.Add("web.editor.newWide", zh ? "新增宽表" : "New wide table");
        catalog.Add("web.editor.editWide", zh ? "编辑宽表" : "Edit wide table");
        catalog.Add("web.editor.identity", zh ? "来源与目标" : "Source & target");
        catalog.Add("web.editor.tableName", zh ? "管道名" : "Pipeline name");
        catalog.Add("web.editor.sourceName", zh ? "源库" : "Source");
        catalog.Add("web.editor.noSource", zh ? "请先在系统配置中添加数据源" : "Add a data source to the configuration first");
        catalog.Add("web.editor.missingSource", zh ? "请选择可用的数据源" : "Select an available source");
        catalog.Add("web.editor.sourceSchema", zh ? "源 Schema" : "Source schema");
        catalog.Add("web.editor.sourceTable", zh ? "源表" : "Source table");
        catalog.Add("web.editor.targetTable", zh ? "Doris 目标表" : "Target table in Doris");
        catalog.Add("web.editor.strategy", zh ? "增量同步" : "Incremental sync");
        catalog.Add("web.editor.incrementalStrategy", zh ? "增量策略" : "Strategy");
        catalog.Add("web.editor.byTime", zh ? "按更新时间" : "Update time");
        catalog.Add("web.editor.byMlog", zh ? "Oracle 变更日志" : "Oracle change log");
        catalog.Add("web.editor.primaryKeys", zh ? "主键列" : "Primary key columns");
        catalog.Add("web.editor.partitionColumn", zh ? "分区列" : "Partition column");
        catalog.Add("web.editor.immutable", zh ? "使用不会变化的创建时间" : "Use an immutable creation timestamp");
        catalog.Add("web.editor.updateTimeColumn", zh ? "更新时间列" : "Update time column");
        catalog.Add("web.editor.updateHint", zh ? "按时间增量同步时必填" : "Required for incremental sync by time");
        catalog.Add("web.editor.lookbackSeconds", zh ? "回溯窗口（秒）" : "Lookback (seconds)");
        catalog.Add("web.editor.oracleMlogTable", zh ? "Oracle 日志表" : "Oracle log table");
        catalog.Add("web.editor.mlogMaxBatchRows", zh ? "每轮日志行数上限" : "Log rows per cycle");
        catalog.Add("web.editor.purgeOracleMlogAfterSync", zh ? "同步后清理已确认的源日志" : "Purge acknowledged source logs after sync");
        catalog.Add("web.editor.purgeHint", zh ? "清理会删除源端日志记录，仅在日志由此管道独占时启用。" : "This deletes source log entries. Enable only for a log dedicated to this pipeline.");
        catalog.Add("web.editor.checks", zh ? "对账与联动" : "Checks & downstream views");
        catalog.Add("web.editor.checksumNumericColumn", zh ? "数值校验列" : "Numeric checksum column");
        catalog.Add("web.editor.checksumColumns", zh ? "哈希校验列" : "Hash checksum columns");
        catalog.Add("web.editor.downstreamMaterializedViews", zh ? "下游物化视图" : "Downstream materialized views");
        catalog.Add("web.editor.multi", zh ? "多个名称用逗号分隔" : "Separate names with commas");
        catalog.Add("web.editor.advanced", zh ? "字段与性能" : "Columns & performance");
        catalog.Add("web.editor.columns", zh ? "同步列" : "Columns to sync");
        catalog.Add("web.editor.discover", zh ? "留空自动探测全部列，指定多列时用逗号分隔。" : "Leave blank to discover all columns, or enter a comma-separated list.");
        catalog.Add("web.editor.expectedSchemaFingerprint", zh ? "预期结构指纹" : "Expected schema fingerprint");
        catalog.Add("web.editor.parallelism", zh ? "读并发" : "Parallel readers");
        catalog.Add("web.editor.writeParallelism", zh ? "写并发" : "Parallel writers");
        catalog.Add("web.editor.batchRowCount", zh ? "每批最大行数" : "Rows per batch");
        catalog.Add("web.editor.maxBatchBytes", zh ? "每批最大字节数" : "Bytes per batch");
        catalog.Add("web.editor.definition", zh ? "宽表定义" : "Wide table definition");
        catalog.Add("web.editor.wideName", zh ? "宽表名" : "Wide table name");
        catalog.Add("web.editor.kind", zh ? "计算方式" : "Processing mode");
        catalog.Add("web.editor.asyncMv", zh ? "异步物化视图" : "Async materialized view");
        catalog.Add("web.editor.sqlScript", zh ? "SQL 脚本" : "SQL script");
        catalog.Add("web.editor.description", zh ? "用途说明" : "Description");
        catalog.Add("web.editor.upstreamTables", zh ? "上游管道" : "Upstream pipelines");
        catalog.Add("web.editor.upstreamHint", zh ? "上游更新后自动触发。多个名称用逗号分隔，留空仅手动执行。" : "Runs after an upstream change. Separate names with commas or leave blank for manual runs.");
        catalog.Add("web.editor.placement", zh ? "分区与分布" : "Partitioning & distribution");
        catalog.Add("web.editor.distributedByColumn", zh ? "分桶列" : "Distribution column");
        catalog.Add("web.editor.auto", zh ? "留空自动分配" : "Leave blank for automatic distribution");
        catalog.Add("web.editor.gracePeriodSeconds", zh ? "宽限期（秒）" : "Grace period (seconds)");
        catalog.Add("web.editor.query", zh ? "聚合查询 SQL" : "Aggregation SQL");
        catalog.Add("web.editor.queryHint", zh ? "填写生成物化视图的查询语句。" : "Enter the query that defines the materialized view.");
        catalog.Add("web.editor.scriptHint", zh ? "多条语句用分号分隔，按照填写顺序在 Doris 执行。" : "Separate statements with semicolons. Doris runs them in the order shown.");
        catalog.Add("web.editor.delete", zh ? "删除配置" : "Remove configuration");
        catalog.Add("web.editor.deleteTable", zh ? "删除管道配置“{0}”？" : "Remove pipeline “{0}”?");
        catalog.Add("web.editor.deleteWide", zh ? "删除宽表配置“{0}”？" : "Remove wide table “{0}”?");
        catalog.Add("web.editor.deleteHint", zh ? "此操作会从配置中移除该项，保留源端和 Doris 中的数据。" : "This removes the configuration entry. Source and Doris data are kept.");
        catalog.Add("web.editor.saved", zh ? "配置已保存" : "Configuration saved");
        catalog.Add("web.editor.removed", zh ? "配置已删除" : "Configuration removed");
        catalog.Add("web.editor.required", zh ? "请填写此项" : "This field is required");
        catalog.Add("web.editor.range", zh ? "请输入 {0} 至 {1} 之间的整数" : "Enter a whole number between {0} and {1}");
        catalog.Add("web.editor.duplicate", zh ? "名称已存在，请换一个名称或打开原配置编辑。" : "This name is in use. Choose another name or edit the existing entry.");
        catalog.Add("web.editor.invalidName", zh ? "名称以英文字母或下划线开头，可包含数字、$ 和 #，最多 128 个字符。" : "Start with a letter or underscore. Use ASCII letters, digits, _, $ or #, up to 128 characters.");
        catalog.Add("web.editor.inMemory", zh ? "此配置仅在当前 Web 进程内生效，重启后不会保留。" : "Changes apply to this web process only and will be lost on restart.");
    }
}
