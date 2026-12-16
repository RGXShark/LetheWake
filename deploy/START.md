# LetheWake

Windows x64 · 解压到普通目录，双击 `Start-LetheWake.cmd`，等待浏览器打开。Linux x64 · 解压后运行 `./lethewake.sh`，在本机访问终端打印的回环地址。无需安装 .NET 或 JVM。Linux 需要系统 ICU、时区数据和标准运行库。

选择「体验示例」，在订单预览页执行首次全量，账本应显示 5 笔。点击追加两笔，再执行两次增量，账本应依次显示 7、7。重置示例会创建独立副本。示例只读写本机文件，不连接业务库。

选择「创建项目」输入新名称，之后用「打开已有项目」恢复。项目位于 Windows 的 `%LOCALAPPDATA%\LetheWake\Projects` 或 Linux 的 `$XDG_DATA_HOME/LetheWake/Projects`（默认 `~/.local/share/LetheWake/Projects`）。用「连接管理」配置实际库，在管道详情预览、检查目标表后手动确认全量。调度启动时立即执行增量，退出 Web 会停止由它启动的调度，不影响独立服务。终端按 Ctrl+C 退出。详细说明见 [中文说明](../README.zh-CN.md#connections)。

## English

Extract the entire archive. On Windows, double-click `Start-LetheWake.cmd`. On Linux, run `./lethewake.sh` and open the printed local URL. The .NET runtime is bundled. Linux requires ICU, time zone data and native system libraries. Keep the terminal open. Press Ctrl+C to quit.

Choose **Try the demo**, preview orders and confirm the first full sync. Append two orders and run two incremental syncs. Check for 5, 7 and 7 ledger entries. Reset creates a new demo directory. Use **Create project** or **Open** for persistent projects. [Connection guide](../README.md#connections).

Start a schedule only after checking the destination. The first incremental sync runs immediately. The schedule stops when the Web process exits. It does not install an OS service. To open a trusted configuration explicitly, pass its absolute path to the Windows launcher or use `./lethewake.sh --config /absolute/path/project.json`. For older V1 relative paths use the original working directory and an absolute path to the Web executable. Review [upgrade and rollback](UPGRADE.md) before migrating.
