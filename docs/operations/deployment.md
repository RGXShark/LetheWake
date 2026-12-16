# Deployment and scheduling

[LetheWake](../../README.md) · [简体中文](deployment.zh-CN.md)

After the initial full sync, choose either the Web scheduler or a standalone daemon. The following Bash example runs incremental syncs every 60 seconds and inspections every 30 minutes. Replace the sample path and pipeline name.

```bash
CFG=/etc/lethewake/lethewake.json
TABLE=mes_work_order
lethewake daemon --config "$CFG" --table "$TABLE" --interval-seconds 60 --inspect-minutes 30
```

Omitting `--table` includes every table in the configuration. Initialize each table first. By default, `HotWindowDays` covers the last 7 days, including today. To check older data in rotation, set `ColdStartDay` and specify how many days to check per run in `ColdDaysPerRun`. Once the checks reach the most recent date, they start over at the original date.

If the Web console and daemon manage the same tables, point both to the same config file and use absolute paths for `StateDbPath` and `Logging.LogDirectory`. Processes that share a state directory use a lock to prevent concurrent writes to the same destination table. That lock cannot coordinate writes across machines with separate state directories.

When you save changes in the Web console, the daemon checks for a new configuration at the start of its next cycle. If you change the project name, state database path, heartbeat path, or logging settings, follow the restart instructions in the console.

**When you first connect your own databases, keep partition checks read-only and retain the source logs.** Verify the backfill results before enabling automatic repairs. For migration, replay, and rollback instructions for existing deployments, see the [upgrade guide](../../deploy/UPGRADE.md).

## Publish and run as a service

### Publishing

Run these PowerShell commands from the repository root to publish self-contained Linux x64 packages. The destination host needs ICU, time zone data, and native system libraries. No separate .NET installation is required. Keep `wwwroot/` with the Web package.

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

For the CLI and Web packages, you can set `LetheWakeTargets` to `mysql+doris` or `oracle+doris`. The first excludes the Oracle driver. The second excludes the MySQL source adapter but keeps MySqlConnector for Doris queries. Watchdog has no database adapter dependencies.

### Linux

Copy the contents of all three publish directories to `/opt/lethewake/`. If you deploy the Web console, include the entire `wwwroot/` directory. Mark the deployed binaries as executable. Give the service account read access to the config file and write access to the state and log directories. Saving changes in the Web console also requires write access to the config directory.

| Path | Purpose |
| --- | --- |
| `/etc/lethewake/lethewake.json` | A copy of the [sample configuration](../../configs/lethewake.sample.json) adapted to your environment |
| `/etc/lethewake/secrets.env` | Environment file for the services. Restrict access to the service account with mode `600`. |
| `/var/lib/lethewake/lethewake.state.db` | `StateDbPath`. The same directory holds the lock files and the default heartbeat file. |
| `/var/log/lethewake` | `Logging.LogDirectory`. The main process, Web console, and Watchdog each write separate logs. |

Adapt this environment file to the sources you use. Quote each connection string in full so Bash treats spaces and semicolons as part of the value. Alerts are off by default. To enable them, set `Alerts.Channel` to a channel such as `WeCom`, `DingTalk`, or `Feishu` and set `WebhookUrlEnv` to the name of the environment variable that holds the webhook URL.

```bash
MES_ORACLE_CONN='User Id=mes_ro;Password=<replace-me>;Data Source=10.0.0.10:1521/ORCL;'
WMS_MYSQL_CONN='Server=10.0.0.20;Port=3306;Database=wms;Uid=wms_ro;Pwd=<replace-me>;'
DORIS_PASSWORD='<replace-me>'
LETHEWAKE_ALERT_WEBHOOK='<replace-me>'
```

For manual runs, use an account that can read this file. Match the time zone to the business time zone of the source data. This example starts the Web console from the installation directory and binds it only to the loopback address. For remote access, route requests through an authenticating proxy in your deployment environment.

```bash
cd /opt/lethewake
export PATH="$PWD:$PATH"
export TZ=Asia/Shanghai
set -a
source /etc/lethewake/secrets.env
set +a
./lethewake-web --config /etc/lethewake/lethewake.json --urls http://127.0.0.1:5080
```

**Before enabling systemd, initialize all configured tables and stop any daemon you started manually.** The [main service](../../deploy/lethewake.service) runs syncs every 60 seconds and partition checks every 30 minutes for all configured tables. Run these commands from the directory containing `deploy/`.

```bash
sudo cp deploy/lethewake.service deploy/lethewake-notify@.service \
  deploy/lethewake-watchdog.service deploy/lethewake-watchdog.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now lethewake.service lethewake-watchdog.timer
sudo systemctl status lethewake.service
sudo systemctl list-timers lethewake-watchdog.timer
sudo journalctl -u lethewake.service -f
```

The [timer](../../deploy/lethewake-watchdog.timer) runs an [independent check](../../deploy/lethewake-watchdog.service) every minute. If the main service enters the failed state, the [failure notification unit](../../deploy/lethewake-notify@.service) reads the last 30 lines of the service journal and calls `notify-crash`. These units do not include a service for the Web console.

### Windows

Replace `linux-x64` with `win-x64` in the publish arguments and use separate output directories. Use Task Scheduler or NSSM to keep the process running. [install-windows-service.ps1](../../deploy/install-windows-service.ps1) only checks the executable and prints suggested commands. Use your chosen hosting tool to register the process.

```powershell
C:\opt\lethewake\lethewake.exe daemon --config C:\opt\lethewake\lethewake.json --interval-seconds 60 --inspect-minutes 30
```

[Pipeline settings](../configuration/pipelines.md) · [CLI and Web API](../reference/commands.md) · [Troubleshooting](troubleshooting.md)
