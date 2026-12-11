# LetheWake

**LetheWake** 是一款零 JVM、基于 **.NET 11（C#）** 的高性能独立数据摆渡、宽表联动与定时巡检自愈引擎，专为 **Oracle（MES / RPT）与 MySQL（WMS / OA）→ Apache Doris 4.x** 场景设计

---

## 一、项目解决什么问题？

在传统制造业 / 企业数仓链路中，常见痛点是：**在行存 OLTP（Oracle）里写存储过程或业务视图拼大宽表，再用重型第三方 ETL 工具定时抽到 Doris**：

- **Oracle 聚合宽表成为性能瓶颈**；
- **全量同步越跑越慢，增量同步又感知不到历史旧数据的 `UPDATE`、手工 SQL 改数或物理 `DELETE`**；
- **引入 Java / Flink / SeaTunnel 等重型框架，运维和资源成本高**。

**LetheWake 采用“纯同步 + ELT 下沉”架构彻底根治上述问题**：

```text
[ Oracle (MES / RPT 基表) ]      [ MySQL (WMS / OA 基表) ]
             │                                │
             └───────────────┬────────────────┘
                             ▼
            [ LetheWake（零 JVM 独立单文件引擎）]
              · 多级并发分片全量（ROWID / 时间区间 / 主键区间）
              · 增量追旧改（UpdateTime 回溯窗口 / Oracle MLOG$_ 日志）
              · 分片本地零分配编码 + 多并发 .NET 11 原生 Zstd 压缩
              · 分区指纹巡检（COUNT + 数值和 + 跨库 MD5 哈希和）+ 原子自愈
                             │
                             ▼  (HTTP Stream Load + MySQL 协议 9030)
      [ Apache Doris 4.x（ODS Unique MoW 基表 + 异步物化视图宽表）]
                             │
             ┌───────────────┴───────────────┐
             ▼                               ▼
     [ DataEase BI 看板 ]          [ Semevia Dome（治理与本体层）]
```

- **宽表聚合全部下沉到 Doris 4.x**（异步物化视图按分区自动增量刷新），彻底释放 Oracle；
- **与上层 BI / 数据中台完全解耦**：通过 Doris 4.x 交接，不侵入业务系统，也不耦合企业权限框架。

---

## 二、核心特性

| 能力维度               | 实现亮点                                                                                                                                                     |
| ------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **零 JVM、极简体积**     | 纯 `.NET 11` 托管实现，内置纯托管 Oracle 驱动（无需装 JDK、无需装 Oracle Instant Client）；Linux 压缩自包含单文件全量仅 **~43 MB**（裁剪为 `mysql+doris` 依赖框架版仅 **~5 MB**）                     |
| **高吞吐流式内核**        | 分片本地 `DorisRowEncoder` 零分配日期 UTF-8 直写 + `\x01`/`\x02` 控制符防串列 + 多并发 `.NET 11` 原生 `ZstandardStream (Fastest)` 压缩；本地合成压测纯引擎吞吐达 **84 万行/秒**（10 万行压后仅 268 KB） |
| **Oracle 三级分片兜底**  | 优先 `ROWID` 物理块分片（`user_extents` / `dba_extents`），无字典权限自动降级为 `PartitionColumn` 时间区间并发分片 → 单主键数值区间分片 → 全表扫描，最小权限账号也能跑满并发                                   |
| **历史变更与删改闭环**      | 支持 `UpdateTime` 回溯窗口增量、Oracle `MLOG$_` 变更日志（有界拉取、主键去重、`__DORIS_DELETE_SIGN__` 删除、提交后自动清理），同步后自动触发 Doris 异步物化视图刷新                                         |
| **定时巡检与原子自愈**      | 按天分区比对 `COUNT(*)`、数值列 `SUM()` 及**跨 Oracle/MySQL/Doris 一致的 MD5-32bit 哈希和**；发现手工 SQL 改数或物理删除后，自动在 Doris 建临时分区重抽并执行 `REPLACE PARTITION` 原子替换（零查询中断、彻底清僵尸行）  |
| **生产级安全与防呆**       | 跨进程表级互斥锁（防并发踩踏 `target_busy`）、SHA-256 Schema 指纹漂移拦截（`source_schema_changed`）、Stream Load 超时 `get_load_state` 终态核实、凭据外置环境变量、企微/钉钉/飞书 Webhook 告警、滚动文件日志    |
| **零手写 SQL 架构**     | 全仓强类型 `SplitSpec` AST + `NameGuard` 白名单 + 唯一 `Translation/*SqlWriter` 翻译点，所有架构边界由 `ArchitectureTests` 自动锁死                                               |
| **原生多语言 & 现代 Web 台** | 内置 `zh-CN` / `en-US` 双语目录（`LocalizationTests` 保证 100% 键对齐），自带零外部 CDN 依赖的企业级 Web 运维控制台（`lethewake-web`，浅色/深色一键切换、全功能可视化操作与后台任务取消） |
| **按 Target 裁剪打包**  | 通过 `-p:LetheWakeTargets=oracle+doris` / `mysql+doris` / `all` 按需编译适配器，不含多余驱动 DLL                                                                         |

---

## 三、仓库结构

```text
lethewake/
├── AGENTS.md                                # 仓内极薄入口索引与架构硬边界
├── LetheWake.slnx · Directory.Build.props   # .NET 11 解决方案与统一编译属性
├── .agents/                                 # 集中化 Agent 规范（skills 随 Git；handoff 本地忽略）
├── configs/
│   ├── lethewake.sample.json                # 完整示例配置（含环境变量凭据、告警与日志）
│   └── doris-4.0-ddl-template.sql           # Doris 4.x ODS Unique Key + 异步物化视图模板
├── deploy/
│   ├── lethewake.service                    # Linux systemd 主守护服务（固定时区 + 失败触发 OnFailure 告警）
│   ├── lethewake-notify@.service            # 独立崩溃告警单元（主进程 OOM/SIGKILL 时抓 journalctl 立即推送）
│   ├── lethewake-watchdog.service           # 独立进程外看门狗巡检单元（调用 lethewake-watchdog check）
│   ├── lethewake-watchdog.timer             # 看门狗定时器（每分钟独立探活，主进程挂后持续复报）
│   ├── install-windows-service.ps1          # Windows 服务/托管引导脚本
│   └── docker-compose.synthetic.yml         # 本地合成测试容器栈（MySQL 8.4 + Doris 4.1.3）
├── src/
│   ├── LetheWake.Contracts/                 # 零依赖契约、强类型 SplitSpec AST 与 DTO
│   ├── LetheWake.Core/                      # 流式管道、DorisRowEncoder、Heartbeat/WatchdogEvaluator、Localization、Notifications
│   ├── LetheWake.Host.Cli/                  # 独立 CLI 与常驻守护进程（lethewake）
│   ├── LetheWake.Host.Web/                  # 零 CDN 依赖的企业级双语 Web 运维控制台（lethewake-web）
│   ├── LetheWake.Host.Watchdog/             # 完全解耦的独立看门狗进程（lethewake-watchdog，零数据库驱动依赖）
│   └── Adapters/                            # 按 target 独立可裁剪打包的适配器
│       ├── LetheWake.Sources.Oracle/
│       ├── LetheWake.Sources.MySql/
│       ├── LetheWake.Sink.Doris/
│       └── LetheWake.Storage.Sqlite/
└── tests/
    └── LetheWake.Tests/                     # 单元测试、架构门禁、SQL 翻译、双语对齐与 20k/100k 合成库 E2E
```

---

## 四、部署前准备

### 1. 源数据库准备

#### Oracle（MES / RPT）

- **强烈建议连接 ADG 只读备库**（或 RPT 单表基表），避免全量同步冲击 MES 主库。

- 最小权限账号只需目标表的 `SELECT` 权限；若希望使用最高效的 `ROWID` 物理块分片，可额外授予 `SELECT ON dba_extents` 与 `SELECT ON all_objects`（无此权限时自动降级为时间区间/主键区间并发分片）。

- 若某核心表需要通过 **`OracleMlog` 实时捕获手工 SQL 改删**，由 DBA 在该基表创建轻量物化视图日志：
  
  ```sql
  CREATE MATERIALIZED VIEW LOG ON MES.WORK_ORDER
  WITH PRIMARY KEY, SEQUENCE INCLUDING NEW VALUES;
  ```
  
  - 需授予同步账号对 `MLOG$_WORK_ORDER` 的 `SELECT` 权限；若开启 `PurgeOracleMlogAfterSync: true`，还需授予该日志表的 `DELETE` 权限。

#### MySQL（WMS / OA）

- 创建只读账号，授予目标表的 `SELECT` 权限及 `INFORMATION_SCHEMA` 只读元数据访问即可。

### 2. Apache Doris 4.x 建表与宽表物化视图

1. **ODS 事实大表**：必须建为 `UNIQUE KEY` + `Merge-on-Write`，并按**不可变创建时间**自动按天分区（**切勿用会修改的 `update_time` 当分区列**）。
   - 可以先用 `lethewake describe --config <配置> --table <表名> --ddl` 自动生成标准 Doris 4.x 建表 SQL（自动把 Key 列排到最前），参考模板见 [configs/doris-4.0-ddl-template.sql](configs/doris-4.0-ddl-template.sql)。
2. **DWS / ADS 业务宽表**：在 Doris 4.x 中创建分区对齐的异步物化视图（`REFRESH AUTO ON MANUAL`），将名称填入配置里的 `DownstreamMaterializedViews`，LetheWake 每次增量写入或分区自愈后会自动触发分区级增量刷新。

---

## 五、构建与打包

构建环境需要 **.NET 11 SDK**（生产目标 Linux 服务器如使用自包含包，则**无需安装任何运行时**）。

### 1. 交叉打包 Linux 服务器零依赖单文件包（推荐）

可直接在 Windows 开发机或 Linux 构建机执行：

```powershell
# ① CLI / 守护进程（全量：Oracle + MySQL + Doris + SQLite，约 42.8 MB）
dotnet publish src/LetheWake.Host.Cli -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false `
  -p:LetheWakeTargets=all -o artifacts/linux-x64-cli

# ② 双语 Web 运维控制台（全量，内置浅色/深色主题与全功能管理）
dotnet publish src/LetheWake.Host.Web -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false `
  -p:LetheWakeTargets=all -o artifacts/linux-x64-web

# ③ 独立进程外看门狗（零数据库驱动、零 SQLite 原生库，独立于主进程运行）
dotnet publish src/LetheWake.Host.Watchdog -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false `
  -o artifacts/linux-x64-watchdog
```

### 2. 按需裁剪 Target 打包

如果某台服务器只同步 MySQL → Doris 或只同步 Oracle → Doris，可用 `-p:LetheWakeTargets=...` 裁剪掉不需要的数据库驱动：

```powershell
# 只含 Oracle -> Doris（不含 MySQL 源适配器）
dotnet publish src/LetheWake.Host.Cli -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false `
  -p:LetheWakeTargets=oracle+doris -o artifacts/linux-x64-oracle

# 只含 MySQL -> Doris（彻底零 Oracle 驱动）
dotnet publish src/LetheWake.Host.Cli -c Release -r linux-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false `
  -p:LetheWakeTargets=mysql+doris -o artifacts/linux-x64-mysql
```

> 若目标 Linux 服务器已安装 `.NET 11 Runtime`，可去掉 `--self-contained true` 打**依赖框架版**（全量约 20 MB，纯 MySQL→Doris 仅约 5 MB）。

---

## 六、Linux 生产服务器部署指南

### 第 1 步：规划目录并上传产物

```bash
sudo mkdir -p /opt/lethewake /etc/lethewake /var/lib/lethewake /var/log/lethewake
```

将 `artifacts/linux-x64-cli/*`、`artifacts/linux-x64-watchdog/*`（以及 `artifacts/linux-x64-web/*`）上传到 `/opt/lethewake/`，并赋执行权限：

```bash
chmod +x /opt/lethewake/lethewake /opt/lethewake/lethewake-watchdog /opt/lethewake/lethewake-web
```

### 第 2 步：配置凭据（推荐环境变量隔离，不明文落盘密码）

创建 `/etc/lethewake/secrets.env` 并收紧权限为 `600`：

```bash
cat <<'EOF' | sudo tee /etc/lethewake/secrets.env > /dev/null
MES_ORACLE_CONN=User Id=mes_ro;Password=YOUR_ORACLE_PWD;Data Source=10.0.0.10:1521/ORCL;
WMS_MYSQL_CONN=Server=10.0.0.20;Port=3306;Database=wms;Uid=wms_ro;Pwd=YOUR_MYSQL_PWD;
DORIS_PASSWORD=YOUR_DORIS_PWD
LETHEWAKE_ALERT_WEBHOOK=https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=YOUR_KEY
EOF
sudo chmod 600 /etc/lethewake/secrets.env
```

复制 [configs/lethewake.sample.json](configs/lethewake.sample.json) 到 `/etc/lethewake/lethewake.json`，将路径和环境变量名对齐：

```json
{
  "ProjectName": "factory-doris-sync",
  "Language": "zh-CN",
  "StateDbPath": "/var/lib/lethewake/lethewake.state.db",
  "Sources": {
    "mes_oracle": {
      "Kind": "Oracle",
      "ConnectionStringEnv": "MES_ORACLE_CONN",
      "FetchSizeBytes": 4194304,
      "CommandTimeoutSeconds": 300
    },
    "wms_mysql": {
      "Kind": "MySql",
      "ConnectionStringEnv": "WMS_MYSQL_CONN",
      "CommandTimeoutSeconds": 300
    }
  },
  "Doris": {
    "FeHttpEndpoints": "http://10.0.0.30:8030",
    "BeHttpEndpoints": "http://10.0.0.31:8040,http://10.0.0.32:8040",
    "DirectToBe": true,
    "QueryHost": "10.0.0.30",
    "QueryPort": 9030,
    "Database": "ods_mfg",
    "Username": "root",
    "PasswordEnv": "DORIS_PASSWORD",
    "Compression": "Zstd",
    "MaxRetries": 3,
    "HttpTimeoutSeconds": 300
  },
  "Inspection": {
    "HotWindowDays": 7,
    "AutoHealOnMismatch": true,
    "RefreshMvAfterHeal": true
  },
  "Alerts": {
    "Channel": "WeCom",
    "WebhookUrlEnv": "LETHEWAKE_ALERT_WEBHOOK",
    "NotifyOnSyncFailure": true,
    "NotifyOnInspectionMismatch": true
  },
  "Logging": {
    "LogDirectory": "/var/log/lethewake",
    "MaxFileBytes": 10485760,
    "RetainedFiles": 10
  },
  "Tables": [
    {
      "Name": "mes_work_order",
      "SourceName": "mes_oracle",
      "SourceSchema": "MES",
      "SourceTable": "WORK_ORDER",
      "TargetTable": "ods_mes_work_order",
      "Columns": [],
      "PrimaryKeys": ["ORDER_ID"],
      "PartitionColumn": "CREATE_TIME",
      "UpdateTimeColumn": "UPDATE_TIME",
      "IncrementalStrategy": "UpdateTime",
      "ChecksumNumericColumn": "QTY",
      "ChecksumColumns": ["ORDER_ID", "STATUS"],
      "Parallelism": 8,
      "WriteParallelism": 4,
      "BatchRowCount": 50000,
      "MaxBatchBytes": 33554432,
      "LookbackSeconds": 120,
      "DownstreamMaterializedViews": ["dws_mes_order_wide"]
    }
  ]
}
```

> **提示**：`Columns` 留空 `[]` 时会自动通过 `DescribeTableAsync` 探测源表全部列；如需防源表被他人偷偷改结构，可在探测后把指纹填入 `"ExpectedSchemaFingerprint": "<sha256>"`。

### 第 3 步：首次上线 5 步联调验证

加载凭据环境变量后，按顺序执行 5 条命令完成首次安全初始化：

```bash
set -a && source /etc/lethewake/secrets.env && set +a
export TZ=Asia/Shanghai

# 1. 验证 Oracle / MySQL / Doris 连通性
/opt/lethewake/lethewake check --config /etc/lethewake/lethewake.json

# 2. 探测源表结构、生成指纹并打印可直接执行的 Doris 4.x 建表 DDL
/opt/lethewake/lethewake describe --config /etc/lethewake/lethewake.json --table mes_work_order --ddl

# （在 Doris 中执行上面打印的 CREATE TABLE 语句及异步物化视图 DDL）

# 3. 样本预览 20 行，核对日期、数值、中文与控制符编码无误
/opt/lethewake/lethewake preview --config /etc/lethewake/lethewake.json --table mes_work_order --limit 20

# 4. 执行并发全量初始化（千万级表推荐 Parallelism=8, WriteParallelism=4, DirectToBe=true）
/opt/lethewake/lethewake sync-full --config /etc/lethewake/lethewake.json --table mes_work_order

# 5. 验证增量同步与热分区巡检对账
/opt/lethewake/lethewake sync-inc --config /etc/lethewake/lethewake.json --table mes_work_order
/opt/lethewake/lethewake inspect  --config /etc/lethewake/lethewake.json --table mes_work_order --heal
```

### 第 4 步：配置 `systemd` 后台常驻 + 独立进程外崩溃/持续告警

使用仓库自带的 4 个解耦 `systemd` 单元模板（主进程与告警看门狗彻底进程隔离，**哪怕主进程 OOM 被内核 `SIGKILL` 杀掉，告警依然持续推送直到恢复**）：

```bash
sudo cp deploy/lethewake.service /etc/systemd/system/
sudo cp deploy/lethewake-notify@.service /etc/systemd/system/
sudo cp deploy/lethewake-watchdog.service /etc/systemd/system/
sudo cp deploy/lethewake-watchdog.timer /etc/systemd/system/
sudo chmod +x /opt/lethewake/lethewake-watchdog

sudo systemctl daemon-reload
sudo systemctl enable --now lethewake
sudo systemctl enable --now lethewake-watchdog.timer

# 查看主守护进程状态、看门狗定时器与实时日志
sudo systemctl status lethewake
sudo systemctl list-timers lethewake-watchdog.timer
sudo journalctl -u lethewake -f
```

**告警与日志去向说明**：
- **滚动文件日志**：主进程写入 `/var/log/lethewake/lethewake.log`（含完整异常堆栈与 Webhook 失败记录），看门狗写入 `lethewake-watchdog.log`，Web 写入 `lethewake-web.log`。
- **进程外崩溃瞬报**：`lethewake.service` 异常退出超过重试上限后由 `systemd` 自动拉起 `lethewake-notify@lethewake.service`，抓取 `journalctl` 最后 30 行并调用 `lethewake-watchdog notify-crash` 推送。
- **进程外持续复报与恢复通知**：`lethewake-watchdog.timer` 每分钟独立检查心跳文件与 PID 存活状态；一旦主进程死亡、假死或连续失败，按 `Watchdog.RepeatAlertIntervalSeconds`（默认 600 秒）持续复报，恢复后自动推送恢复通知；健康时可选 Ping 外部 `DeadMansSwitchUrlEnv` 防整机断网。

### 第 5 步：部署双语 Web 运维控制台（`lethewake-web`）

Web 控制台与守护进程共享配置、SQLite 状态库、心跳文件和日志目录（通过表级文件互斥锁安全防冲突），零外部 CDN 依赖（断网内网开箱即用）：

```bash
set -a && source /etc/lethewake/secrets.env && set +a
/opt/lethewake/lethewake-web --config /etc/lethewake/lethewake.json --urls http://0.0.0.0:5080
```

打开浏览器访问 `http://<server-ip>:5080/`，涵盖 5 大功能页：
- **运行总览**：主守护进程实时心跳/看门狗状态灯、一键检测 Oracle/MySQL/Doris 连通性与延迟、一键发送测试告警、核心 KPI 与 4 步上线引导；
- **同步管道**：按源库/关键词搜索、全库批量增量/只读巡检、可视化表单**新增/编辑/删除同步表**（原子写回配置）、分层操作菜单（增量、巡检自愈、只读巡检、单分区日期选择器补数、手动刷新下游物化视图、一键复制/下载 Doris DDL、表格化样本预览、带二次确认的全量同步）；
- **同步与巡检历史**：按表和失败状态筛选，点击行滑出详情抽屉查看完整报错与逐分区差异明细（支持在差异分区旁一键补数）；
- **实时日志与看门狗**：切换查看主进程/看门狗/Web 日志、按 ERROR 过滤与关键词搜索、立即执行 Watchdog 检查；
- **后台任务中心 & 系统配置**：右上角实时查看执行中任务并支持**中途取消**；系统配置页脱敏展示全部源库/Doris/告警/看门狗配置（绝不回显明文密码）。

> **安全建议**：生产环境建议仅监听 `127.0.0.1:5080`，并在前侧通过 Nginx 挂载内网鉴权或 HTTPS 访问。

---

## 七、Windows 服务器部署

1. 在本地或构建机打 `win-x64` 包：
   
   ```powershell
   dotnet publish src/LetheWake.Host.Cli -c Release -r win-x64 --self-contained true `
     -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false `
     -p:LetheWakeTargets=all -o artifacts/win-x64-cli
   ```

2. 使用 [deploy/install-windows-service.ps1](deploy/install-windows-service.ps1) 或 NSSM / Windows 任务计划程序托管 `lethewake.exe daemon --config ...`。

---

## 八、CLI、Watchdog 与 Web API 速查

### CLI 命令（`lethewake`）

```text
lethewake check     --config <路径> [--lang zh-CN|en-US]
lethewake describe  --config <路径> [--table <表名>] [--ddl] [--lang zh-CN|en-US]
lethewake preview   --config <路径> [--table <表名>] [--limit 20] [--lang zh-CN|en-US]
lethewake sync-full --config <路径> [--table <表名>] [--lang zh-CN|en-US]
lethewake sync-inc  --config <路径> [--table <表名>] [--lang zh-CN|en-US]
lethewake inspect   --config <路径> [--table <表名>] [--heal | --no-heal] [--lang zh-CN|en-US]
lethewake daemon    --config <路径> [--table <表名>] [--interval-seconds 60] [--inspect-minutes 30] [--lang zh-CN|en-US]
```

**标准退出码**：`0` 成功 · `1` 执行失败 · `2` 参数或配置错误 · `130` Ctrl+C 取消。

### 独立看门狗命令（`lethewake-watchdog`）

```text
lethewake-watchdog check        --config <路径> [--lang zh-CN|en-US]
lethewake-watchdog daemon       --config <路径> [--interval-seconds 60] [--lang zh-CN|en-US]
lethewake-watchdog notify-crash --config <路径> [--unit lethewake.service] [--reason <原因>] [--log-tail-lines 30]
```

### Web 控制台核心 REST API

| 接口 | 说明 |
| --- | --- |
| `GET /api/overview` | 运行总览 KPI、编译目标与主守护进程心跳/看门狗状态 |
| `GET /api/config/sanitized` | 脱敏系统配置（隐藏一切明文密码） |
| `POST /api/check` | 实时检测全部源库与 Doris 连通性及延迟 |
| `GET/POST/PUT/DELETE /api/tables` | 同步表清单查询与可视化增删改（原子写回 JSON） |
| `GET /api/tables/{name}/describe` · `preview` | 探测列映射/指纹/Doris DDL 与表格化样本预览 |
| `POST /api/tasks/run` · `GET /api/tasks` · `POST /api/tasks/{id}/cancel` | 启动可取消的后台同步/巡检/单分区补数/刷新 MV 任务 |
| `GET /api/history/sync` · `inspect` | 同步历史与巡检差异记录（支持按表与失败过滤） |
| `GET /api/logs` | 在线查看主进程 / 看门狗 / Web 日志（支持级别与关键词过滤） |
| `POST /api/watchdog/check` · `POST /api/alerts/test` | 执行 Watchdog 状态自检与发送测试 Webhook 告警 |
| `GET/POST/PUT/DELETE /api/wide-tables` | 管理 Doris 4.x 宽表视图（异步物化视图 `AsyncMv` 与多步 Doris SQL `SqlScript`） |
| `GET /api/wide-tables/{name}/ddl` · `POST .../deploy` · `.../run` | 生成 Doris 4.x 建视图 DDL、一键部署到 Doris、触发刷新并查询集群实时 `mv_infos` 状态 |

---

## 九、本地开发与测试

```powershell
# 全量编译与单元测试（含架构门禁、SQL 翻译防注入、双语对齐与 20k/100k 全栈合成库 E2E）
dotnet build LetheWake.slnx
dotnet test LetheWake.slnx

# （可选）拉起本地 Docker MySQL 8.4 + Doris 4.1.3 合成环境
docker compose -f deploy/docker-compose.synthetic.yml up -d
```

---

## 十、常见问题排查（FAQ）

1. **Linux 上增量总是差 8 小时或漏最近几小时数据**
   - 检查 Linux 服务器时区是否默认 `UTC`，务必在 `systemd` 或 shell 中设置 `TZ=Asia/Shanghai`，保持与厂区 Oracle `DATE` 墙上时间一致。
2. **报错 `target_busy`**
   - 说明同一张表当前已有另一轮同步或巡检正在持有互斥锁（位于 `<StateDbPath 目录>/.lethewake.locks/`）；待前序任务完成即可，或检查是否有异常挂起进程。
3. **报错 `source_schema_changed`**
   - 源表结构发生了增删改列，与记录的 SHA-256 指纹不符。先执行 `lethewake describe --table <表名>` 核对变更，在 Doris 同步加列后更新 `ExpectedSchemaFingerprint` 再恢复同步。
4. **千万行全量怎么压出最高吞吐**
   - 配置 `DirectToBe: true`（填入 `BeHttpEndpoints` 绕过 FE `307` 转发）、`Compression: "Zstd"`、`Parallelism: 8`、`WriteParallelism: 4`、`BatchRowCount: 50000~100000`。
5. **Oracle 宽精度 `NUMBER(38)` 字段会溢出吗？**
   - 不会。Oracle 适配器遇到超出 C# `decimal` 28 位精度的列会自动回退为 `OracleDecimal` 精确字符串透传。
