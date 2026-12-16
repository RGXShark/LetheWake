# 部署与定时同步

[LetheWake](../../README.zh-CN.md) · [English](deployment.md)

首次全量完成后，可在网页设置定时同步，或单独运行守护进程。下面的 Bash 示例每 60 秒同步增量，每 30 分钟巡检一次。请替换配置路径和管道名。

```bash
CFG=/etc/lethewake/lethewake.json
TABLE=mes_work_order
lethewake daemon --config "$CFG" --table "$TABLE" --interval-seconds 60 --inspect-minutes 30
```

省略 `--table` 会处理配置中的所有表，请先逐表完成初始化。`HotWindowDays` 默认检查包含今天在内的 7 天。需要轮流检查更早的数据时，填写 `ColdStartDay` 和每轮检查的天数 `ColdDaysPerRun`。检查到最近的日期后，会从原来的起点重新开始。

使用控制台和守护进程管理同一批表时，请让两个程序读取同一份配置，并把 `StateDbPath` 和 `Logging.LogDirectory` 填写成绝对路径。共享状态目录的进程可以避免同时写入同一张目标表，使用独立状态目录的两台机器无法通过这把锁协调写入。

在页面上保存配置后，守护进程会在下一轮开始时检查新版本。如果修改了项目名、状态库路径、心跳路径或日志设置，请按页面提示重启。

**第一次接入自己的库时，建议先保留只读巡检和源日志。** 确认补数结果符合预期后，再考虑启用自动修复。已有环境的迁移、回放和回退步骤见[升级指南](../../deploy/UPGRADE.md)。

## 打包和服务托管

### 发布程序

从仓库根目录用 PowerShell 发布。以下命令生成 Linux x64 自包含包。目标机无需单独安装 .NET，仍需 ICU、时区数据和系统原生库。Web 包还需保留 `wwwroot/`。

```powershell
$publish = @(
    '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=false'
)
dotnet publish src/LetheWake.Host.Cli @publish -p:LetheWakeTargets=all -o artifacts/linux-x64-cli
dotnet publish src/LetheWake.Host.Web @publish -p:LetheWakeTargets=all -o artifacts/linux-x64-web
dotnet publish src/LetheWake.Host.Watchdog @publish -o artifacts/linux-x64-watchdog
```

CLI 和 Web 的 `LetheWakeTargets` 可改为 `mysql+doris` 或 `oracle+doris`。前者不打包 Oracle 驱动，后者不打包 MySQL 源适配器，但保留 Doris 查询所需的 MySqlConnector。Watchdog 无数据库适配器依赖。

### Linux

将三个发布目录中的文件复制到 `/opt/lethewake/`。若部署 Web，同时复制完整的 `wwwroot/`。给已部署的程序添加执行权限，并让运行账号能够读取配置、写入状态和日志目录。通过 Web 保存配置还需要配置目录的写权限。

| 路径 | 用途 |
| --- | --- |
| `/etc/lethewake/lethewake.json` | 由[示例配置](../../configs/lethewake.sample.json)复制并调整 |
| `/etc/lethewake/secrets.env` | 服务读取的环境变量文件，限制为运行账号可读，权限 `600` |
| `/var/lib/lethewake/lethewake.state.db` | `StateDbPath`，其目录同时存放锁文件和默认心跳文件 |
| `/var/log/lethewake` | `Logging.LogDirectory`，分别记录主程序、Web 和 Watchdog 日志 |

环境文件示例如下。按实际使用的源填写，连接串整体加引号，避免 Bash 把空格和分号解释为命令分隔。告警默认关闭，启用时设置 `Alerts.Channel`（如 `WeCom`、`DingTalk` 或 `Feishu`）并通过 `WebhookUrlEnv` 指定环境变量。

```bash
MES_ORACLE_CONN='User Id=mes_ro;Password=<替换>;Data Source=10.0.0.10:1521/ORCL;'
WMS_MYSQL_CONN='Server=10.0.0.20;Port=3306;Database=wms;Uid=wms_ro;Pwd=<替换>;'
DORIS_PASSWORD='<替换>'
LETHEWAKE_ALERT_WEBHOOK='<替换>'
```

手动操作时，以能读取该文件的账号运行。时区应与源数据的业务时钟一致。下例在程序目录启动 Web，仅监听本机回环地址。远程访问时通过部署环境的鉴权代理转发。

```bash
cd /opt/lethewake
export PATH="$PWD:$PATH"
export TZ=Asia/Shanghai
set -a
source /etc/lethewake/secrets.env
set +a
./lethewake-web --config /etc/lethewake/lethewake.json --urls http://127.0.0.1:5080
```

**启用 systemd 前，先完成配置内所有表的初始化，停止手动运行的守护进程。** [主服务](../../deploy/lethewake.service)没有限定单表，使用 60 秒同步间隔和 30 分钟巡检间隔。以下命令在含 `deploy/` 的目录执行。

```bash
sudo cp deploy/lethewake.service deploy/lethewake-notify@.service \
  deploy/lethewake-watchdog.service deploy/lethewake-watchdog.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now lethewake.service lethewake-watchdog.timer
sudo systemctl status lethewake.service
sudo systemctl list-timers lethewake-watchdog.timer
sudo journalctl -u lethewake.service -f
```

[定时器](../../deploy/lethewake-watchdog.timer)每分钟触发一次[独立检查](../../deploy/lethewake-watchdog.service)。[故障通知单元](../../deploy/lethewake-notify@.service)在主服务进入失败状态时读取最近 30 行服务日志并调用 `notify-crash`。这些单元不包含 Web 服务。

### Windows

把发布参数中的 `linux-x64` 换为 `win-x64`，并使用单独的输出目录。通过任务计划程序或 NSSM 托管常驻进程。[install-windows-service.ps1](../../deploy/install-windows-service.ps1) 只检查可执行文件并打印建议命令，实际注册由托管工具完成。

```powershell
C:\opt\lethewake\lethewake.exe daemon --config C:\opt\lethewake\lethewake.json --interval-seconds 60 --inspect-minutes 30
```

[管道配置](../configuration/pipelines.zh-CN.md) · [CLI 与 Web API](../reference/commands.zh-CN.md) · [故障排查](troubleshooting.zh-CN.md)
