namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddPluginCommands(Dictionary<string, string> catalog, bool zh)
    {
        catalog.Add("plugins.help", zh
            ? "插件目录可由 --plugins <目录> 指定。\n  plugins list | validate | describe <ID> [--json]\n  config migrate --config <原文件> [--dry-run | --output <新文件>] [--json]\n  pending --all-mappings [--json]"
            : "Set the plugin directory with --plugins <directory>.\n  plugins list | validate | describe <id> [--json]\n  config migrate --config <input> [--dry-run | --output <new file>] [--json]\n  pending --all-mappings [--json]");
        catalog.Add("plugins.catalog", zh ? "插件目录 {0}，共 {1} 个提供方" : "Catalog {0}, {1} providers");
        catalog.Add("plugins.check", zh ? "连接 {0} 正常" : "Connection {0} is available");
        catalog.Add("plugins.starting", zh ? "开始执行{0}同步，管道 {1} → {2}.{3}" : "Starting {0} sync, pipeline {1} → {2}.{3}");
        catalog.TryAdd("error.plugin_restart_required", zh ? "插件启用清单已经变化，请重启宿主。" : "The plugin selection changed. Restart the host.");
        catalog.TryAdd("error.plugin_execution_failed", zh ? "插件执行失败，请核对配置和运行日志。" : "Plugin execution failed. Review configuration and diagnostics.");
        catalog.TryAdd("error.filter_target_requires_rebuild", zh ? "过滤规则变化，请先在空目标重建并核实数据。" : "Rebuild on a clean target and verify the modified filter before switching.");
        catalog.TryAdd("error.plugin_resource_env_unsupported", zh ? "源路径、目标和架构等资源标识需显式配置。" : "Configure resource identifiers explicitly, including paths and schemas.");
        catalog.Add("plugins.migration", zh ? "迁移检查 {0}，共 {1} 条管道，源文件保留。" : "Migration check {0}, {1} pipelines. Original file retained.");
        catalog.Add("plugins.mismatch", zh ? "迁移后的映射或物理锁发生变化，未生成新文件。" : "Migration would change the mapping or target lock. No file created.");
        catalog.Add("plugins.counts", zh ? "转换跳过 {0} 行，输出 {1} 行，已核实 {2} 行。" : "Transform skipped {0}, emitted {1}, verified {2} rows.");
        catalog.Add("plugins.open", zh ? "管道 {0} · 映射 {1} · {2} · {3} · {4}" : "Pipeline {0} · mapping {1} · {2} · {3} · {4}");
        catalog.TryAdd("error.plugin_capability_unsupported", zh ? "当前管道不支持此操作。" : "This operation is unavailable on the selected pipeline.");
        catalog.TryAdd("error.plugin_missing", zh ? "请核对提供方 ID 和启用清单。" : "Check the provider ID and enabled packages.");
        catalog.TryAdd("error.recovery_binding_mismatch", zh ? "请恢复该批次原有插件和分批规则再核实。" : "Restore the original plugin and batching settings before recovery.");
        catalog.TryAdd("error.recovery_format_unsupported", zh ? "无法读取此版本的恢复记录。" : "This recovery record version is unsupported.");
        catalog.TryAdd("error.transform_schema_changed", zh ? "转换后结构已变化，请核实映射。" : "The transformed schema changed. Review the mapping.");
        catalog.TryAdd("error.source_range_incomplete", zh ? "数据源未确认读取完成。" : "The source did not confirm completion of this range.");
        catalog.TryAdd("error.migration_env_required", zh ? "请先将明文凭据改为环境变量引用。" : "Use environment references for credentials before migrating.");
    }
}
