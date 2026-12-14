namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddEditorUxMessages(Dictionary<string, string> catalog, bool zh)
    {
        void Add(string key, string cn, string en) => catalog.Add("web.editor." + key, zh ? cn : en);
        Add("essentialHint", "先填写连接、名称和同步方式。带 * 的项目必填，其他设置按需展开。", "Choose connections, names, and sync mode first. Fields marked * are required. Open other settings as needed.");
        Add("sourceConnection", "读取连接", "Source connection");
        Add("targetConnection", "写入连接", "Target connection");
        Add("sourceObject", "源数据集", "Source dataset");
        Add("targetObject", "目标数据集", "Target dataset");
        Add("syncMode", "同步方式", "Sync mode");
        Add("transformAdvanced", "写入前转换（可选）", "Transform before writing (optional)");
        Add("downstream", "下游联动（可选）", "Downstream actions (optional)");
        Add("sourceInstance", "来源实例 {0}", "Source instance {0}");
        Add("targetInstance", "目标实例 {0}", "Target instance {0}");
        Add("lastSeen", "上次运行 {0}", "Last run {0}");
        Add("noInstance", "实例标识可在连接配置中查看", "View instance IDs in connection settings");
        Add("upstreamAvailable", "可选的上游管道，点击添加或移除", "Available upstream pipelines. Select to add or remove.");
        Add("upstreamNone", "当前没有写入同一目标的管道，可手动填写名称。", "No pipelines write to this target. You may enter a name manually.");
        Add("upstreamIncompatible", "请选择写入此宽表目标的管道。", "Choose pipelines that write to this wide table's target.");
    }
}
