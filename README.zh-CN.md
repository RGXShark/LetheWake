<p align="center"><img src="docs/wordmark.svg" width="300" alt="LetheWake"></p>

# LetheWake

[English](README.md) · **简体中文**

[![Release](https://img.shields.io/github/v/release/RGXShark/LetheWake?style=flat-square&color=173942)](https://github.com/RGXShark/LetheWake/releases/latest) [![License](https://img.shields.io/badge/license-Apache--2.0-173942?style=flat-square)](LICENSE) ![.NET 11](https://img.shields.io/badge/.NET-11-173942?style=flat-square) ![Windows and Linux](https://img.shields.io/badge/x64-Windows%20%7C%20Linux-173942?style=flat-square)

**把 Oracle 和 MySQL 表同步到 Apache Doris 4.x。** 支持全量和增量同步、按天巡检和分区修复。发现某天的数据有差异时，可以只重建那一天。LetheWake 使用 C# 开发，可通过插件扩展。

[下载](https://github.com/RGXShark/LetheWake/releases/latest) · [快速体验](#quickstart) · [连接数据库](#connections) · [控制台截图](#screenshots) · [插件 SDK](#plugins) · [路线图](#roadmap) · [文档](#docs)

[![LetheWake 运行总览，工单表从 Oracle 同步到 Doris，12 月 11 日的分区少了 47 行](docs/screenshots/overview.jpg)](docs/screenshots/overview.jpg)

*运行总览（模拟数据）　12 月 11 日的工单分区在 Oracle 中有 12,840 行，在 Doris 中少了 47 行。*

<a name="quickstart"></a>

## 三分钟体验离线同步

按操作系统选择一个免安装包并完整解压。两个包都自带 .NET 运行时，离线示例无需安装 JVM、Docker 或 SDK，也不用准备数据库。

| 系统 | 下载 | 启动控制台 |
| --- | --- | --- |
| Windows x64 | [LetheWake-win-x64.zip](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-win-x64.zip) | 双击 `Start-LetheWake.cmd`，浏览器会自动打开。 |
| Linux x64 | [LetheWake-linux-x64.tar.gz](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-linux-x64.tar.gz) | 在解压目录执行 `./lethewake.sh`，打开终端打印的地址。 |

下载后可对照 [SHA256SUMS.txt](https://github.com/RGXShark/LetheWake/releases/latest/download/SHA256SUMS.txt) 校验文件。使用期间请保留终端窗口。Linux 用户请查看[系统依赖](deploy/START.md)。

1. 选择 **体验示例**，预览 5 笔订单，确认首次全量同步。
2. 追加 2 笔订单，运行一次增量同步。此时账本应有 **7 笔**。
3. 再运行一次增量同步，账本应当仍为 **7 笔**。

示例只读写本地文件。重置示例会创建新副本，保留之前的数据。在终端按 `Ctrl+C` 可停止服务。

[安装与启动](docs/getting-started/installation.zh-CN.md) · [故障排查](docs/operations/troubleshooting.zh-CN.md) · [从源码运行](docs/development/build.zh-CN.md)（仅源码编译需要 .NET 11 SDK）

<a name="databases"></a>

## 目前支持的数据库

| 数据库 | 在 LetheWake 中的用途 | 目前可以做什么 |
| --- | --- | --- |
| [Oracle](src/Adapters/LetheWake.Sources.Oracle/) | 数据源 | 分片全量读取、按更新时间读取增量。配置物化视图日志后，还可以通过 `OracleMlog` 读取新增、修改和删除记录。无需安装 Oracle Instant Client。 |
| [MySQL](src/Adapters/LetheWake.Sources.MySql/) | 数据源 | 分片全量读取、按更新时间回溯读取增量。可以按天巡检，发现漏掉的修改和物理删除。目前没有接入 binlog。 |
| [Apache Doris 4.x](src/Adapters/LetheWake.Sink.Doris/) | 写入目标 | 通过 Stream Load 批量写入，核实写入结果，按天对账和替换分区，刷新异步物化视图或执行配置好的 SQL 脚本。 |
| [SQLite](src/Adapters/LetheWake.Storage.Sqlite/) | 本地状态库 | 保存每条管道的同步进度、批次、历史记录和待办。仅供程序内部使用。 |

可以在同一个项目中同时使用这两种来源。内置连接器暂不支持把 Oracle 或 MySQL 作为写入目标，也不能直接在这两个库之间互相同步。仓库中的文件源和本地账本用来演示插件接口，不计入数据库支持列表。

<a name="connections"></a>

## 连接自己的数据库

建议先用测试表。选择 **创建项目** 并命名。已有项目可从 **项目** 中重新打开。

### 1. 准备一个源库和一个目标库

| 用途 | 教程 | 准备内容 |
| --- | --- | --- |
| 源库 | [Oracle](docs/databases/oracle.zh-CN.md) | 服务名或 SID、表所属用户、表名、只读账户。 |
| 源库 | [MySQL](docs/databases/mysql.zh-CN.md) | 库名、表名、允许同步主机访问的只读账户。 |
| 目标库 | [Doris](docs/databases/doris.zh-CN.md) | FE 查询端口、FE HTTP 地址、库名和专用写入账户。 |

### 2. 保存并测试连接

**每条连接只选一种凭据来源。** 选择「本机加密保存」后，无需再设置系统环境变量。服务使用其他账户运行时，可用环境变量，或在服务账户下重新绑定。

打开 **连接管理**，选择源库，使用 **本机加密保存**。填入连接参数后点击 **测试连接**，成功后点击 **保存连接**。用同样的方法配置 Doris。测试草稿不会自动保存。

如果示例提示 `missing_secret_env`，请打开对应连接补充凭据。总览会检查全部已配置连接，包括暂时不用的示例源。

[连接配置](docs/configuration/connections.zh-CN.md) · [凭据存储与轮换](docs/CONNECTIONS.zh-CN.md)

<a name="sync-table"></a>

### 3. 完成首次同步

1. 在 **同步管道** 选择源表和目标表，核对主键、分区列、更新时间列和样本数据。
2. 检查建议的 Doris 表结构。若目标表不存在，确认后建表，或交给 DBA 创建。
3. 执行首次全量同步。修改测试行并更新 `UPDATE_TIME`，再执行增量同步，到 Doris 核对新值。
4. 先运行 **只读巡检**，确认差异和日期后，再决定是否重建对应分区。

**全量同步可能保留目标表中多余的行。** 对按天分区的表，可通过巡检发现源端物理删除造成的差异。无分区列的表需要单独核对。

[首次同步教程](docs/getting-started/first-sync.zh-CN.md) · [管道配置](docs/configuration/pipelines.zh-CN.md) · [CLI 与 Web API](docs/reference/commands.zh-CN.md)

<a name="deployment"></a>

### 4. 设置定时同步

初始化后，在管道中设置同步和巡检间隔。启动调度会立即运行一次增量，请先核对自动修复设置。切换项目前先停止调度。关闭浏览器标签页不会停止服务。

[部署与调度](docs/operations/deployment.zh-CN.md) · [升级与回退](deploy/UPGRADE.md)

<a name="screenshots"></a>

## 控制台一览

| Oracle 连接管理 | 同步管道 |
| :---: | :---: |
| [![Oracle 连接管理](docs/screenshots/connections.jpg)](docs/screenshots/connections.jpg) | [![同步管道](docs/screenshots/pipelines.jpg)](docs/screenshots/pipelines.jpg) |

| 分区巡检 | 宽表视图 |
| :---: | :---: |
| [![分区巡检](docs/screenshots/inspections.jpg)](docs/screenshots/inspections.jpg) | [![宽表视图](docs/screenshots/wide-table.jpg)](docs/screenshots/wide-table.jpg) |

[控制台导览](docs/getting-started/console.zh-CN.md)

## 适合哪些场景

比如工厂用 MES 管理生产工单，用 WMS 管理出入库。想知道一批工单完工后实际入库了多少，可以先把工单表和入库明细表分别同步到 Doris，再在 Doris 中把两张表关联起来，供报表查询。

已经同步过的工单，后来又有人手工修改了怎么办？如果工单状态改成了“已完工”，`UPDATE_TIME` 却没变，按更新时间同步就可能漏掉这次修改。两边的工单数量也一样，单看行数发现不了。把工单状态加入校验列以后，LetheWake 可以按天核对两边的数据。找到有差异的日期后，只需要重新同步这一天的数据。

LetheWake 可重命名列、转换类型、映射值和过滤行。多表关联、聚合交给 Doris。若业务必须依赖 MySQL binlog 或内置的其他写入目标，请先核对[路线图](#roadmap)。

[架构与代码导读](docs/development/architecture.zh-CN.md) · [性能与测试条件](docs/reference/benchmarks.zh-CN.md)

<a name="plugins"></a>

## 扩展 LetheWake

假设你想接入一种新的数据源，或者在写入以前，把不同业务系统里的状态码统一成同一种写法。源端读取、逐行转换和目标写入可以分开实现。现有的 Oracle、MySQL 和 Doris 连接器跟随宿主一起发布，**原来的配置可以继续用，首次启动也不需要准备插件目录。**

下载 [Plugin SDK](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-plugin-sdk.zip)，使用 .NET 11 SDK 在仓库外开发数据源、转换或写入插件。宿主无需重新编译。插件在宿主进程内运行，请只启用可信包。

[插件开发入门](docs/development/plugins.zh-CN.md) · [从源码运行](docs/development/build.zh-CN.md)

<a name="roadmap"></a>

## 未来的扩展方向

希望以后换一套业务系统或分析库时，仍然能沿用现有的进度管理、对账和故障恢复流程。新增数据库时，会分别说明能从哪里读、能往哪里写，以及哪些操作可以自动恢复。

**以下是候选方向，目前还不能直接使用，发布顺序和时间尚未确定。**

| 方向 | 希望解决的问题 |
| --- | --- |
| 更多数据源 | 考虑接入 PostgreSQL、SQL Server 等数据库，让这些系统里的业务表也能参与全量同步、增量读取和对账。 |
| 更多写入目标 | 考虑支持 ClickHouse 等分析库。针对每个目标库分别验证批量写入、重复提交、更新删除和失败恢复，再说明它支持哪些操作。 |
| 更多转换能力 | 在现有逐行变换的基础上，评估复杂字段拆分、数据质量规则和可复用的转换配置。 |
| 更多增量读取方式 | 评估 MySQL binlog 等变更日志，让没有可靠更新时间列的表也能跟踪修改和删除。 |

每种新数据库都要分别验证读取、写入、故障恢复和对账能力，验证通过后再加入支持列表。

## 预检、映射、恢复核查与运行诊断（W3）

W3 控制台新增四条“先读后写”的运维路径，均为本地离线操作；预检与预览只读，不授权后续危险动作。

- **主动预检**：运行前在管道操作菜单点击 Preflight，或执行 `lethewake preflight --config <路径> --table <表名> --op full --json`。报告按阻断/提醒/可执行/未知分组，给出机器码、受影响列、下一步与追踪 ID（CLI 退出码 0 可继续、1 阻断、2 参数错误、130 已取消）。预检不产生源端读取、目标 PUT、DDL、确认、刷新或水位写入；之后的真实执行会重新核对权限、结构、配置。缺表时的建表是另一次有时效的独立确认。
- **字段类型映射**：Mapping 页签列出每列的原始类型、精度/标度、允许的目标类型、风险与原因；未确认或有损的决定不进入 DDL。显式确认保存到管道的 `MappingOverrides`（CLI：`lethewake mapping inspect|preview|apply --config <路径> --table <表名> [--override <列=类型[:理由]>] [--reset <列>] [--confirm] [--json]`），重启后同一决定继续驱动 DDL、全量/增量编码和核对。不接受任意 SQL。
- **未结批次受控恢复**：Recovery 页按已核验/待核查/未知/冲突/失败分类（已核验不再误计入待处理），稳定翻页，按完整标签查看详情。重新核查只追加只读证据，预览不等于执行；确认已核验批次的本地安全动作需要服务端一次消费、有时限的审批令牌，在原锁下重新校验并写入 SQLite 审计（`lethewake recovery list|detail|recheck|preview|audit --config <路径> …`）。未知批次绝不重发、推进、刷新或替换。
- **运行诊断**：任务详情关联运行级摘要，包含阶段耗时分位（P50/P95/P99、样本量与时间范围）、吞吐、字节、批次数、重试与钉住的首错；未采集阶段显示“未采集”而不是 0。抽屉先预览脱敏、有界、带版本的报告，再导出（`lethewake diagnostics summary|export --config <路径> [--preview] [--out <路径>]`）。凭据、Authorization 头、URL 令牌、连接串、原始 SQL/响应、业务行和本机绝对路径不会进入导出；诊断采集或导出失败不改变同步结果，也不掩盖首错。

  默认不跨进程留存：不带 `--input` 的 `diagnostics` 命令只读取当前 CLI 进程内存。如需在独立进程查看刚完成的同步或巡检，请在源命令显式留存脱敏报告，再用 `--input` 读取该文件（支持含中文与空格的路径）：

  ```powershell
  # 1) 运行摘要收尾后写入一次；不传 --diagnostics-out 时不会创建任何报告文件。
  lethewake sync-full --config <路径> --table orders --diagnostics-out "报告 目录/订单 诊断.json"
  lethewake sync-inc  --config <路径> --diagnostics-out "报告 目录/增量 诊断.json"
  lethewake inspect   --config <路径> --table orders --diagnostics-out "报告 目录/巡检 诊断.json"

  # 2) 从另一个 CLI 进程读取；projectName 必须与当前配置严格相等（Ordinal）。
  lethewake diagnostics summary --config <路径> --input "报告 目录/订单 诊断.json" --table orders --limit 20 --json

  # 3) 预览只把脱敏 JSON 打印到 stdout，绝不写任何文件。
  lethewake diagnostics export --config <路径> --input "报告 目录/订单 诊断.json" --preview --json

  # 4) 原子导出为新报告；目标已存在时绝不覆盖。
  lethewake diagnostics export --config <路径> --input "报告 目录/订单 诊断.json" --out "报告 目录/导出 诊断.json" --json
  ```

  `--diagnostics-out <路径>` 是 `sync-full`、`sync-inc`、`inspect` 的可选参数：在运行摘要收尾后执行，成功的退出码 `0` 与可控失败的退出码 `1` 都会尝试留存，且只持久化脱敏导出成功返回的字节；不带该参数时行为与以往一致，不留存任何文件。写入先刷入同目录唯一临时文件 `<文件名>.<guid>.tmp`，再以不覆盖方式原子移动；目标已存在（`diagnostics_file_exists`）、目录不可写或路径非法（`diagnostics_write_failed`）、导出失败（`diagnostics_export_failed`）只向 stderr 输出独立告警并写入日志，绝不改变主命令退出码（取消仍返回 `130`）。`--diagnostics-out` 缺路径值、值为空白或以 `--` 开头时，在运行前报参错并返回 `2`。

  `--input <路径>` 按不可信输入处理：读取前检查是否为可读普通文件、大小是否在 `--max-bytes` 内且不超过 8 MiB 硬上限，JSON 根是否为对象、`schemaVersion` 是否为 1、`projectName` 是否非空且与当前配置项目按 Ordinal 严格相等（否则报 `diagnostics_project_mismatch`，严防跨项目读取）、`runs` 是否为对象数组。随后整棵树再次经过脱敏边界，再按不区分大小写的 `--table` 筛选，并按 `--max-runs`、`--max-events`、`--max-bytes`、`--timeout-ms` 有界裁剪且重新计算计数。缺失、不可读、损坏、版本不符、超限或跨项目输入会在 stderr 输出带机器码的本地化错误并返回退出码 `2`；超时返回 `1`。`--preview` 仅打印到 stdout，绝不写文件；`--out` 使用同一原子非覆盖写入器，目标已存在或不可写时返回 `1` 并清理本次临时文件，绝不损坏已有文件。未传 `--input` 时，JSON 新增 `source: "process_memory"` 与本地化 `hint`，文本模式明确提示当前命令只读取本进程内存（默认不跨进程留存），并给出在同步时加 `--diagnostics-out <path>`、再在此传入 `--input <path>` 的跨进程用法。

<a name="docs"></a>

## 核对写入结果

在管道详情的对账页查看缺失行、多余行和字段差异。写入成功只能说明本批写入的结果。如何确认整表、设置周期和保护目标数据，见[数据核验指南](docs/databases/verification.zh-CN.md)。

## 文档索引

| 任务 | 文档 |
| --- | --- |
| 开始使用 | [安装与启动](docs/getting-started/installation.zh-CN.md) · [控制台导览](docs/getting-started/console.zh-CN.md) · [首次同步教程](docs/getting-started/first-sync.zh-CN.md) |
| 数据库准备 | [Oracle](docs/databases/oracle.zh-CN.md) · [MySQL](docs/databases/mysql.zh-CN.md) · [Doris](docs/databases/doris.zh-CN.md) |
| 配置 | [连接配置](docs/configuration/connections.zh-CN.md) · [凭据存储与轮换](docs/CONNECTIONS.zh-CN.md) · [管道配置](docs/configuration/pipelines.zh-CN.md) |
| 运维 | [部署与调度](docs/operations/deployment.zh-CN.md) · [故障排查](docs/operations/troubleshooting.zh-CN.md) · [CLI 与 Web API](docs/reference/commands.zh-CN.md) |
| 开发 | [从源码运行](docs/development/build.zh-CN.md) · [架构与代码导读](docs/development/architecture.zh-CN.md) · [插件开发入门](docs/development/plugins.zh-CN.md) · [性能与测试条件](docs/reference/benchmarks.zh-CN.md) |

<a name="oracle-mlog"></a>

Oracle 变更日志与物理删除见 [OracleMlog](docs/databases/oracle.zh-CN.md#oracle-mlog)。

只读备库、无序号共享日志或历史批次无法确认时，可从「同步管道 → 独立副本」或 CLI [构建和发布独立副本](docs/databases/replica.zh-CN.md)。刷新会扫描整张源表，传输变化行及删除标记，确认后才切换独立读取视图。

## 许可证

LetheWake 采用 [Apache License 2.0](LICENSE)（`Apache-2.0`）。第三方依赖和独立发布的插件遵循各自的许可证。
