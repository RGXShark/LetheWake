namespace LetheWake.Core.Localization;

public static partial class Messages
{
    private static void AddDatabaseEditorMessages(Dictionary<string, string> catalog, bool zh)
    {
        void Add(string key, string cn, string en) => catalog.Add("web.database." + key, zh ? cn : en);
        Add("title", "连接管理", "Manage connections");
        Add("credential_store_permissions", "请检查运行账户对本机凭据目录和配置文件的读写权限。", "Check the service account's access to the local credential directory and configuration file.");
        Add("credential_store_unavailable", "无法定位本机凭据目录，请检查运行账户或使用环境变量。", "Local credential storage is unavailable. Check the service account or use environment variables.");
        Add("add", "新增数据库连接", "Add database connection");
        Add("edit", "配置连接", "Configure connection");
        Add("name", "连接名称", "Connection name");
        Add("kind", "数据库类型", "Database type");
        Add("mode", "凭据来源", "Credentials");
        Add("local", "本机加密保存", "Encrypted on this computer");
        Add("env", "使用环境变量", "Use environment variables");
        Add("saved", "保留现有凭据", "Keep current credentials");
        Add("envName", "连接串环境变量名", "Connection string variable");
        Add("passwordEnv", "密码环境变量名", "Password variable");
        Add("host", "主机地址", "Host");
        Add("port", "端口", "Port");
        Add("database", "数据库名", "Database");
        Add("service", "服务名或 SID", "Service name or SID");
        Add("sid", "使用 SID（默认使用 Service Name）", "Use SID instead of service name");
        Add("user", "用户名", "Username");
        Add("password", "密码", "Password");
        Add("fe", "FE HTTP 地址（多个用英文逗号分隔）", "FE HTTP URLs (comma-separated)");
        Add("query", "FE 查询主机", "FE query host");
        Add("queryPort", "查询端口", "Query port");
        Add("notice", "凭据由运行 Web 的本机账户加密保存。CLI 和守护进程请使用同一账户。更换凭据需重新填写，原密码不会回显。", "Credentials are encrypted for the local account running the Web host. Run the CLI and daemon as that account. Re-enter credentials to replace them. Stored passwords are never shown.");
        Add("envHelp", "只填写变量名。请在启动 Web、CLI 和守护进程的环境中提供变量值，修改后重启相应进程。仅在网页输入名称不会设置系统变量。", "Enter a variable name only. Set the value in the environment of each host and restart it after changes. This form does not change system variables.");
        Add("savedHelp", "可以直接测试或修改非敏感连接参数并保留现有密码。如需更换密码或改用环境变量，请切换凭据来源。", "Test the saved connection or update non-sensitive settings while keeping the stored password. Switch credential mode to replace the password or use environment variables.");
        Add("inline", "原配置内联", "Existing inline value");
        Add("configured", "已配置，尚未测连", "Configured, not yet tested");
        Add("missing", "未配置或当前账户无法读取", "Missing or unavailable to this account");
        Add("test", "测试连接", "Test connection");
        Add("testing", "正在测试…", "Testing…");
        Add("ok", "连接成功。尚未验证同步所需的全部权限。", "Connected. Sync privileges have not been verified.");
        Add("save", "保存连接", "Save connection");
        Add("savedOk", "连接已保存。未执行同步。", "Connection saved. No sync was started.");
        Add("back", "返回列表", "Back to list");
        Add("local_editor_only", "请从运行 Web 的本机访问 127.0.0.1，并确认已启用配置编辑。", "Open the console on the host via 127.0.0.1 with configuration editing enabled.");
        Add("missing_secret_env", "未找到凭据，请配置本机登录信息或检查环境变量。", "Credentials missing. Configure local credentials or check the environment variable.");
        Add("connection_test_failed", "连接失败，请核对地址、账户、密码及数据库访问权限。", "Connection failed. Check the host, credentials, and database permissions.");
        Add("connection_timeout", "连接超时，请检查主机和端口。", "Connection timed out. Check the host and port.");
        Add("connection_invalid", "请检查主机、端口、库名和登录信息。", "Check the host, port, database and sign-in details.");
        Add("connection_identity_invalid", "连接名称重复或类型不匹配。", "Duplicate connection name or incompatible type.");
        Add("env_name_invalid", "请填写有效的环境变量名称，不能填写密码或连接串。", "Enter a valid environment variable name, never a password or connection string.");
        Add("credential_required", "请重新输入密码。", "Enter the password again.");
        Add("username_env_managed", "用户名由 UsernameEnv 管理，请在服务环境中修改。", "UsernameEnv controls this username. Update the service environment.");
        Add("config_version_conflict", "配置已变化，请返回列表并重新打开。", "Configuration changed. Reopen the connection from the list.");
        Add("failed", "操作失败。请检查连接配置、本机存储权限和项目待办。", "Operation failed. Check connection settings, local storage permissions, and pending work.");
        Add("confirm", "确认保存连接", "Save connection?");
        Add("impact", "将更新 {0}。更换数据库可能需要重新初始化关联管道。保存不会执行同步。", "Update {0}? Changing databases can require reinitializing pipelines. Saving does not start a sync.");
        Add("untested", "尚未测试当前输入。", "Current settings have not been tested.");
        Add("plugin", "其他插件连接请在「配置」中管理。", "Manage other plugin connections in Config.");
        Add("replace", "更换本机凭据", "Replace local credentials");
        Add("noEnv", "未绑定环境变量", "No variable configured");
        Add("ready", "凭据可用", "Credentials available");
        Add("disabled", "此发行包未包含所需驱动。", "This build does not include the required driver.");
        Add("connection_in_use", "关联管道存在未完成的批次或待办，请先处理后再操作。", "Linked pipelines have unfinished batches or pending work. Resolve them first.");
        Add("connection_descriptor_unsupported", "该 Oracle TNS 描述符包含多个地址或额外参数，无法安全改写地址。请直接在连接串中修改，或仅更新密码等非地址信息。", "This Oracle TNS descriptor has multiple addresses or extra parameters and cannot be rewritten safely. Edit the connection string directly or update non-address settings only.");
    }
}
