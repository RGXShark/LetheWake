namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddFlowMessages(Dictionary<string, string> catalog, bool zh)
    {
        void Add(string key, string cn, string en) => catalog.Add("web.flow." + key, zh ? cn : en);
        Add("setup", "创建第一条同步管道", "Create your first pipeline");
        Add("setupHint", "先连接两端，再选择要同步的表。保存配置不会自动写入数据。", "Connect a source and destination, then choose a table. Saving does not start a sync.");
        Add("source", "读取源", "Source");
        Add("sink", "写入目标", "Destination");
        Add("pipeline", "同步管道", "Pipeline");
        Add("sourceHint", "从哪个数据库或文件读取？", "Where should the data come from?");
        Add("sinkHint", "把数据写到哪里？", "Where should the data go?");
        Add("pipelineHint", "选择数据表和同步方式", "Choose tables and a sync mode");
        Add("ready", "已配置 {0} 个连接", "{0} configured");
        Add("manage", "管理连接", "Manage connections");
        Add("addSource", "添加数据源", "Add source");
        Add("addSink", "添加写入目标", "Add destination");
        Add("needDoris", "宽表需要 Doris 连接。可先在配置中添加写入目标。", "Wide tables require a Doris connection. Add a destination in Settings first.");
        Add("createFirst", "还没有同步管道。选择「新增管道」开始配置。", "No pipelines yet. Select Add pipeline to get started.");
        Add("newPipeline", "首次全量同步", "Run initial full sync");
        Add("firstHint", "先预览样本，确认字段正确后执行首次全量同步。", "Preview a sample, then run the initial full sync.");
        Add("firstShort", "待首次全量", "Full sync required");
        Add("startSetup", "查看并初始化", "Review and initialize");
        Add("unsupportedCheck", "不适用", "Not applicable");
        Add("technical", "技术信息", "Technical details");
        Add("progressSaved", "已记录进度", "Checkpoint saved");
        Add("viewTask", "查看任务", "View task");
        Add("viewRuns", "查看记录", "View runs");
        Add("viewChecks", "查看巡检", "View checks");
        Add("readOnly", "只读巡检", "Check only");
        Add("checkAndRepair", "巡检并修复", "Check and repair");
        Add("checkFirst", "运行只读巡检，先查看差异。此操作不会修改目标数据。", "Run a read-only check to see differences. No target data will change.");
        Add("beforeFull", "执行首次全量同步", "Run initial full sync");
        Add("fullTitle", "确认全量同步", "Confirm full sync");
        Add("fullCopy", "读取 {0} 的全部数据并写入 {1}。此操作可能增加源端负载。", "Read all rows from {0} and write them to {1}. This can increase source load.");
        Add("repairScope", "将从 {0} 重新读取 {1} 的数据，替换 {2} 当天的整个分区。完成后会复核结果。", "Reload {1} from {0} and replace the entire daily partition of {2}. The result will be verified.");
        Add("repairAll", "检查 {0}，并替换 {1} 所有存在差异的受检分区。", "Check {0} and replace every mismatched partition in the checked range on {1}.");
        Add("refreshPending", "下游刷新待确认", "View refresh pending");
        Add("refreshHint", "同步数据已写入，下游视图刷新尚未确认。可查看视图的实时状态。", "Data written. Check live view status while its refresh awaits confirmation.");
        Add("previousDiffs", "当时发现 {0} 个差异分区", "Original mismatches · {0}");
        Add("hot", "最近 {0} 天", "Last {0} days");
        Add("cold", "另含本轮历史巡检范围", "Also includes this cycle’s historical range");
        Add("started", "正在执行", "Running");
        Add("blocked", "以下管道暂时无法执行此操作。请先处理或单独运行其他管道。", "These pipelines are not ready. Resolve them first or run the other pipelines individually.");
        Add("busy", "该管道已有任务在执行，请查看任务进度。", "A task is already running for this pipeline. Check its progress.");
        Add("noRepeat", "该分区已有更新的处理结果，请先复查当前记录。", "This partition has a newer result. Check the latest report first.");
        Add("checkTotals", "校验值：源端 {0}，目标端 {1}", "Checksums: source {0}, target {1}");
        Add("inspectionBefore", "补数前发现 {0} 个差异分区，已复核 {1} 个", "Before repair · {0} mismatches · Verified {1}");
        Add("diffCount", "待处理 {0} 个分区", "Partitions to review · {0}");
        Add("deployment", "尚未建表", "Not deployed yet");
        Add("deployHint", "先核对建表语句，建表成功后即可查看结果。", "Review the definition and deploy the view to preview its rows.");
        Add("definition", "查看建表语句", "View definition");
        Add("deployed", "已部署 {0}", "Deployed {0}");
        Add("submitted", "已提交 {0} 的刷新请求，完成状态请到 Doris 查询。", "Refresh requested for {0}. Check Doris for completion.");
        Add("script", "脚本 {0} 已执行", "Script {0} executed");
        Add("checkSummary", "巡检 {0} 张表，跳过 {1} 张。差异 {2} 个分区，已补数 {3} 个，已复核 {4} 个。", "Tables inspected {0} · Skipped {1} · Mismatches {2} · Repaired {3} · Verified {4}");
        Add("syncSummary", "已处理 {0} 张表，写入 {1} 行。", "Tables processed {0} · Rows written {1}");
        Add("repairSummary", "已补数并复核 {0} 分区，写入 {1} 行。", "Repaired and verified {0}, wrote {1} rows.");
        Add("refreshSummary", "已提交 {0} 个视图的刷新请求。", "View refresh requests submitted · {0}");
        Add("allReady", "连接已就绪，现在可以新建管道。", "Both connections are ready. Create a pipeline to continue.");
        Add("timeMode", "按更新时间", "By update time");
        Add("sequenceMode", "按日志序号", "Ordered sequence");
        Add("manualOnly", "仅全量同步", "Full sync only");
        Add("noHeart", "未连接守护进程", "Daemon not connected");
        Add("noHeartHelp", "不影响在网页中手动执行任务。", "You can still run tasks manually from the console.");
    }
}
