namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddPluginWebMessages(Dictionary<string, string> catalog, bool zh)
    {
        void Add(string key, string cn, string en) => catalog.Add("web.plugins." + key, zh ? cn : en);
        Add("connections", "插件连接", "Plugin connections");
        Add("newConnection", "添加连接", "Add connection");
        Add("editConnection", "编辑连接", "Edit connection");
        Add("alias", "连接名称", "Connection name");
        Add("instance", "实例标识", "Instance ID");
        Add("role", "用途", "Role");
        Add("provider", "提供方", "Provider");
        Add("source", "读取源", "Source");
        Add("sink", "写入目标", "Target");
        Add("providers", "已装配的插件", "Installed providers");
        Add("catalog", "Web 插件目录版本", "Web catalog version");
        Add("activeCatalog", "守护进程目录版本", "Daemon catalog version");
        Add("restart", "插件清单已变更，请排空任务后重启。", "Plugin selection changed. Drain tasks and restart.");
        Add("drift", "插件目录版本不同，请核对部署并重启。", "Catalogs differ. Check the deployment and restart.");
        Add("pending", "全部未结任务 · 含旧映射", "Open work across all mappings");
        Add("none", "没有未结任务", "No open work");
        Add("unavailable", "状态库暂时无法提供完整清单。", "The state store cannot provide a complete inventory.");
        Add("restore", "恢复匹配的插件版本后重启。选项版本 {0}", "Restore the matching plugin and restart. Options version {0}");
        Add("env", "只填环境变量名称", "Environment variable name only");
        Add("semantic", "会影响进度映射", "Affects checkpoint identity");
        Add("required", "请填写{0}", "Enter {0}");
        Add("invalid", "{0} 的值无效", "Invalid value for {0}");
        Add("readonly", "只读 · 请核对配置和插件版本", "Read only · Check the configuration and plugin versions");
        Add("transforms", "逐行转换", "Row transforms");
        Add("addStep", "添加步骤", "Add step");
        Add("up", "上移", "Move up");
        Add("down", "下移", "Move down");
        Add("remove", "删除", "Delete");
        Add("check", "测试", "Test");
        Add("saved", "连接已更新", "Connection updated");
        Add("connected", "连接成功 · {0} 毫秒", "Connected · {0} ms");
        Add("setup", "请先在配置中添加可用的源连接和目标连接。", "Add an available source and target in Settings first.");
        Add("noDoris", "宽表需要已启用的 Doris 连接。", "Wide tables require an active Doris connection.");
        Add("changed", "映射已改变，原进度不会自动沿用。确认保存？", "This changes the mapping. Previous progress will not carry over automatically. Save?");
        Add("counts", "转换跳过 {0} · 输出 {1} · 已核实 {2}", "Skipped {0} · Emitted {1} · Verified {2}");
        Add("input", "输入列", "Input columns");
        Add("output", "输出列", "Output columns");
        Add("options", "查看能力", "View capabilities");
        catalog.Add("web.editor.targetName", zh ? "目标连接" : "Target connection");
        catalog.Add("web.editor.bySequence", zh ? "只追加有序序列" : "Append-only sequence");
        catalog.Add("web.editor.fullOnly", zh ? "仅全量" : "Full sync only");
        catalog.TryAdd("error.config_version_conflict", zh ? "配置已变更，请刷新后重试。" : "Configuration changed. Refresh and try again.");
        catalog.TryAdd("error.config_v2_required", zh ? "请升级控制台或使用支持 V2 的客户端。" : "Update the console or use a V2-capable client.");
        catalog.TryAdd("error.catalog_version_conflict", zh ? "插件目录已变更，请刷新后重试。" : "Catalog changed. Refresh and try again.");
        catalog.TryAdd("error.plugin_options_unsupported", zh ? "当前插件不能编辑此版本的选项。" : "The installed plugin cannot edit these options.");
        catalog.TryAdd("error.plugin_option_invalid", zh ? "请检查选项类型及范围。" : "Check the option types and ranges.");
        catalog.TryAdd("error.plugin_option_required", zh ? "缺少必填选项。" : "A required option is missing.");
        catalog.TryAdd("error.pipeline_connection_invalid", zh ? "管道引用的连接不存在或用途不符。" : "A pipeline connection is missing or has the wrong role.");
    }
}
