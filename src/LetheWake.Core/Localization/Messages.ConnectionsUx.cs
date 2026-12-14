namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddConnectionsUxMessages(Dictionary<string, string> catalog, bool zh)
    {
        void Add(string key, string cn, string en) => catalog.Add("web.connections." + key, zh ? cn : en);
        Add("sourceHint", "从这里读取数据。", "Read data from this connection.");
        Add("sinkHint", "将数据写入这里。", "Write data to this connection.");
        Add("nameHint", "管道用这个名称选择连接。保存后不可改名。", "Pipelines use this name. It cannot be renamed after saving.");
        Add("optionalInstance", "实例标识（选填）", "Instance ID (optional)");
        Add("instanceHint", "为实际的数据库或文件集指定固定标识，例如 orders-prod。同一实例始终用同一标识。", "Choose a stable ID for the database or file set, such as orders-prod. Reuse it for the same instance.");
        Add("autoSource", "留空时根据数据源的连接信息识别实例。", "Leave blank to identify the instance from the source connection.");
        Add("autoSink", "留空时用 Doris 查询主机和端口识别集群。", "Leave blank to identify the Doris cluster by query host and port.");
        Add("missing", "还没有可用的插件。请检查安装和启用状态。", "No provider is available. Check which plugins are installed and enabled.");
        Add("parameters", "连接参数", "Connection settings");
        Add("env", "只填服务端的环境变量名，请勿输入密码或连接串。", "Enter the server environment variable name only. Keep passwords and connection strings out of this field.");
        Add("relative", "相对路径从服务端配置文件所在目录开始。", "Relative paths start in the server configuration file’s directory.");
        Add("relativeTo", "相对路径从服务端配置目录 {0} 开始。", "Relative paths start in the server configuration directory {0}.");
        Add("progress", "更改这些设置后，相关管道可能无法沿用原来的同步进度。", "Changing these settings may prevent affected pipelines from resuming at their previous position.");
        Add("save", "保存连接", "Save connection");
        Add("saving", "正在保存…", "Saving…");
        Add("duplicate", "已有同名连接，请换一个名称。", "A connection already uses this name. Choose another.");
        Add("identityInvalid", "请检查连接用途和实例标识。外置插件需要填写实例标识。", "Check the role and instance ID. External plugins require an instance ID.");
        Add("oneDoris", "此配置只能有一个 Doris 目标。请编辑已有连接。", "This configuration supports one Doris target. Edit the existing connection.");
        Add("referenced", "仍有管道使用这个连接。请先修改相关管道。", "A pipeline still uses this connection. Update it first.");
        Add("ioError", "无法访问文件，请检查服务端的文件路径和读写权限。", "Check the file path and access permissions on the server.");
        Add("invalid", "请核对连接参数和服务端配置。", "Check the connection settings and server configuration.");
        Add("conflict", "配置或插件已变更。当前输入已保留，请核对最新配置后再编辑。", "The configuration or plugins changed. Your input is still here. Review the latest settings before editing again.");
        Add("failed", "请检查连接设置后重试。", "Check the connection settings and try again.");
        Add("confirmRemove", "确定删除连接“{0}”？", "Delete connection “{0}”?");
        Add("reloadNeeded", "连接已保存，暂时无法确认最新配置。请重新读取，避免重复保存。", "Saved, but the latest configuration could not be confirmed. Reload it before continuing.");
        Add("updatedAgain", "保存成功。配置随后又有变化，请在配置页核对最新连接。", "Saved. The configuration changed again. Review the latest connections in Settings.");
        Add("retry", "重新读取配置", "Reload configuration");
        Add("check", "测试连接", "Test connection");
        Add("checking", "正在测试连接…", "Testing the connection…");
        Add("checkFailed", "测试失败。{0}", "Connection test failed. {0}");
        Add("edit", "编辑", "Edit");
        Add("sourceSaved", "源连接已保存", "Source connection saved");
        Add("sinkSaved", "目标连接已保存", "Target connection saved");
        Add("addSource", "添加源连接", "Add source");
        Add("addSink", "添加目标连接", "Add target");
        Add("create", "新建管道", "Create pipeline");
        Add("needSource", "再添加一个源连接，指定从哪里读取数据。", "Add a source to specify where to read data.");
        Add("needSink", "再添加一个目标连接，指定将数据写到哪里。", "Add a target to specify where to write data.");
        Add("ready", "已有源连接和目标连接，可以新建管道。", "You have a source and a target. You can now create a pipeline.");
        Add("empty", "还没有连接。建管道前，先添加一个读取源和一个写入目标。", "No connections yet. Add a source and a target before creating a pipeline.");
    }
}
