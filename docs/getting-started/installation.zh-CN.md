# 使用免安装包

[LetheWake](../../README.zh-CN.md) · [English](installation.md)

从 [GitHub Releases](https://github.com/RGXShark/LetheWake/releases/latest) 下载 Windows x64 ZIP 或 Linux x64 压缩包，对照 `SHA256SUMS.txt` 核对文件后完整解压。免安装包包含 .NET 运行时。从 GitHub 下载源码 ZIP 时，仍需按下文安装 SDK。

- **Windows**。双击 `Start-LetheWake.cmd`。服务就绪后自动打开浏览器，运行期间保留窗口。
- **Linux**。在解压目录运行 `./lethewake.sh`，访问终端打印的本机地址。系统需安装 ICU、时区数据和基础运行库。
- **体验示例**。预览五笔本地订单，确认首次全量。追加两笔，运行两次增量。账本应依次显示 5、7、7 笔。重置会创建新的独立目录，原示例保留。
- **创建项目**。命名项目，配置两端连接，选择源表和目标表。「列出表」最多返回 500 个名称，也能手填。核对结构、主键、分区列和样本。目标表尚未建立时，先在「结构」检查 SQL，单独确认「创建缺失的目标表」。已有表不会被替换。需要自定义分桶或副本数时请 DBA 审核后单独执行。
- **定时同步**。完成初始化后进入管道，设置增量与巡检间隔。启动后立即执行一次增量，操作前核对项目的自动修复设置。切换项目前先停止定时同步。关闭浏览器标签页不会停止服务，在终端按 `Ctrl+C` 退出 Web 和它启动的定时进程。开机自启请使用下方的服务部署方法。

在「项目」中重新打开已保存的项目。也可以向 Windows 启动器传入可信配置文件绝对路径，Linux 使用 `./lethewake.sh --config /绝对路径/project.json`。凭据轮换、账户权限、V1 迁移、回退步骤和源码启动方式见[配置字段手册](../CONNECTIONS.zh-CN.md)。项目目录及启动命令见 [START.md](../../deploy/START.md)。

使用源码请看[从源码运行](../development/build.zh-CN.md)。

下一步 · [首次同步教程](first-sync.zh-CN.md) · [故障排查](../operations/troubleshooting.zh-CN.md)
