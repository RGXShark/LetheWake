# LetheWake · 轻量、可扩展的 .NET ETL/ELT 引擎

[English](README.md) · **简体中文**

LetheWake 用来**在数据库之间做全量和增量同步，并自动核对两边的数据是否一致**。可以用命令行同步一张表，也可以让程序定时运行，在自带的网页控制台里查看进度、查找差异和补数。项目用 C# 和 .NET 11 编写，运行时不依赖 JVM。

**目前内置的数据库同步路径是 Oracle / MySQL → Apache Doris 4.x。** 写入前可以逐行改名、转换类型、映射值或过滤数据。多表关联和汇总仍然在 Doris 中执行。也可以单独开发读取、转换或写入插件，不需要重新编译 CLI 和 Web。

[快速上手](#quickstart) · [连接配置](#connections) · [数据库支持](#databases) · [插件开发](#plugins) · [控制台截图](#screenshots) · [部署与运维](#deployment) · [未来方向](#roadmap)

[![LetheWake 运行总览，工单表从 Oracle 同步到 Doris，12 月 11 日的分区少了 47 行](docs/screenshots/overview.jpg)](docs/screenshots/overview.jpg)

*运行总览（模拟数据）　12 月 11 日的工单分区在 Oracle 中有 12,840 行，在 Doris 中少了 47 行。*

比如工厂用 MES 管理生产工单，用 WMS 管理出入库。想知道一批工单完工后实际入库了多少，可以先把工单表和入库明细表分别同步到 Doris，再在 Doris 中把两张表关联起来，供报表查询。

已经同步过的工单，后来又有人手工修改了怎么办？如果工单状态改成了“已完工”，`UPDATE_TIME` 却没变，按更新时间同步就可能漏掉这次修改。两边的工单数量也一样，单看行数发现不了。把工单状态加入校验列以后，LetheWake 可以按天核对两边的数据。找到有差异的日期后，只需要重新同步这一天的数据。

<a name="databases"></a>

## 目前支持的数据库

| 数据库 | 在 LetheWake 中的用途 | 目前可以做什么 |
| --- | --- | --- |
| [Oracle](src/Adapters/LetheWake.Sources.Oracle/) | 数据源 | 分片全量读取、按更新时间读取增量。配置物化视图日志后，还可以通过 `OracleMlog` 读取新增、修改和删除记录。无需安装 Oracle Instant Client。 |
| [MySQL](src/Adapters/LetheWake.Sources.MySql/) | 数据源 | 分片全量读取、按更新时间回溯读取增量。可以按天巡检，发现漏掉的修改和物理删除。目前没有接入 binlog。 |
| [Apache Doris 4.x](src/Adapters/LetheWake.Sink.Doris/) | 写入目标 | 通过 Stream Load 批量写入，核实写入结果，按天对账和替换分区，刷新异步物化视图或执行配置好的 SQL 脚本。 |
| [SQLite](src/Adapters/LetheWake.Storage.Sqlite/) | 本地状态库 | 保存每条管道的同步进度、批次、历史记录和待办。仅供程序内部使用。 |

可以在同一个项目中同时使用这两种来源。内置连接器暂不支持把 Oracle 或 MySQL 作为写入目标，也不能直接在这两个库之间互相同步。仓库中的文件源和本地账本用来演示插件接口，不计入数据库支持列表。

<a name="quickstart"></a>

## 第一次使用，如何打开 LetheWake

### 直接使用免安装包

从 [GitHub Releases](https://github.com/RGXShark/LetheWake/releases/latest) 下载 Windows x64 ZIP 或 Linux x64 压缩包，对照 `SHA256SUMS.txt` 核对文件后完整解压。免安装包包含 .NET 运行时。从 GitHub 下载源码 ZIP 时，仍需按下文安装 SDK。

- **Windows**。双击 `Start-LetheWake.cmd`。服务就绪后自动打开浏览器，运行期间保留窗口。
- **Linux**。在解压目录运行 `./lethewake.sh`，访问终端打印的本机地址。系统需安装 ICU、时区数据和基础运行库。
- **体验示例**。预览五笔本地订单，确认首次全量。追加两笔，运行两次增量。账本应依次显示 5、7、7 笔。重置会创建新的独立目录，原示例保留。
- **创建项目**。命名项目，配置两端连接，选择源表和目标表。「列出表」最多返回 500 个名称，也能手填。核对结构、主键、分区列和样本。目标表尚未建立时，先在「结构」检查 SQL，单独确认「创建缺失的目标表」。已有表不会被替换。需要自定义分桶或副本数时请 DBA 审核后单独执行。
- **定时同步**。完成初始化后进入管道，设置增量与巡检间隔。启动后立即执行一次增量，操作前核对项目的自动修复设置。切换项目前先停止定时同步。关闭浏览器标签页不会停止服务，在终端按 `Ctrl+C` 退出 Web 和它启动的定时进程。开机自启请使用下方的服务部署方法。

在「项目」中重新打开已保存的项目。也可以向 Windows 启动器传入可信配置文件绝对路径，Linux 使用 `./lethewake.sh --config /绝对路径/project.json`。凭据轮换、账户权限、V1 迁移、回退步骤和源码启动方式见[配置字段手册](docs/CONNECTIONS.zh-CN.md)。项目目录及启动命令见 [START.md](deploy/START.md)。

### 从源码运行

**只想看看页面，或者了解一次同步是怎么完成的，可以先不准备数据库。** 仓库里附带了工单表和库存流水表的配置示例，测试也会自行准备数据。先启动本地 Web 服务，再用浏览器访问它。直接打开 `wwwroot/index.html` 无法读取管道配置和同步记录。

**下载源码 → 安装 .NET SDK → 编译项目 → 启动控制台 → 查看示例管道。**

下面的步骤只用到 .NET SDK 和浏览器。Node.js 用于后面的前端测试。

示例配置默认使用中文。点击控制台右上角的 **EN** 可以切换到英文，也可以在本地配置副本中设置 `"Language": "en-US"`，将英文设为默认语言。

### Windows

1. **下载并解压源码。** 在仓库页面点击 **Code → Download ZIP**，把压缩包完整解压到本地。已经用 Git 克隆过的可以直接使用现有目录。
2. **安装 .NET 11 SDK。** 在 [.NET 下载页](https://dotnet.microsoft.com/download/dotnet/11.0)选择适合自己系统的 SDK，版本要求见 [global.json](global.json)。只安装运行时无法从源码编译项目。
3. **进入项目目录。** 打开能同时看到 `README.md`、`LetheWake.slnx`、`configs` 和 `src` 的文件夹，在地址栏输入 `powershell` 并回车。下文的命令都从这个目录开始运行。
4. **编译项目。** 依次运行下面两条命令。第一条会显示当前项目使用的 SDK 版本，第二条会还原依赖并编译。第一次还原依赖通常需要联网，等到显示编译成功、0 个错误后再继续。

   ```powershell
   dotnet --version
   dotnet build LetheWake.slnx -c Release
   ```

5. **准备一份自己的配置。** 在同一个窗口运行下面的命令。它会把[示例配置](configs/lethewake.sample.json)复制为 `configs/local.demo.json`。以后在页面上保存的修改会写进这份副本，已有的副本会保留。

   ```powershell
   if (-not (Test-Path -LiteralPath 'configs/local.demo.json')) {
       Copy-Item -LiteralPath 'configs/lethewake.sample.json' -Destination 'configs/local.demo.json'
   }
   ```

6. **启动网页。** 运行下面的命令。看到终端显示监听地址后，用浏览器打开 <http://127.0.0.1:5080/>。

   ```powershell
   dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
   ```

打开“同步管道”，第一次使用示例配置时，可以看到 `mes_work_order` 和 `wms_inventory_log` 两条管道。能看到这两个名称，说明网页已经可以读取本地配置。此时还没有执行同步，页面里没有历史记录，提示“未连接守护进程”也是正常的。

**使用网页时请保留启动它的终端窗口。** 在这个窗口按 `Ctrl+C` 可以停止服务。以后再打开时，进入同一个目录，运行第 6 步的命令即可。更新过源码后，先重新执行第 4 步。

### Linux

安装与 [global.json](global.json) 兼容的 .NET 11 SDK，在项目目录打开终端，依次运行下面的命令。

```bash
dotnet --version
dotnet build LetheWake.slnx -c Release
test -e configs/local.demo.json || cp configs/lethewake.sample.json configs/local.demo.json
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

在运行服务的电脑上访问 <http://127.0.0.1:5080/>。上面的地址只供本机访问。如果安装在另一台服务器上，请参考后面的[部署说明](#deployment)。

### 想先试一次同步

保持网页运行，另开一个终端进入项目目录。完成前面的编译后，Windows 和 Linux 都可以运行下面这条命令。

```bash
dotnet test tests/LetheWake.Tests -c Release --no-build --filter "FullyQualifiedName~RunTableSyncAsync_FullAndIncremental"
```

看到 **1 个测试通过**，就已经在本机跑完了一次全量和一次增量同步。这个[示例](tests/LetheWake.Tests/SyncEngineServiceTests.cs)里一开始有 5 行数据，每批最多写 2 行，所以分成了 3 批。全量结束后触发一次宽表刷新，再读入 2 行变化，最后保存的日志序号为 `99`。

这里使用项目中的同步引擎和临时 SQLite 数据库，源库和 Doris 的响应由测试程序模拟。**测试使用自己的状态库，运行结果不会出现在刚才打开的网页里。** 如果想看看页面如何显示分区差异和上下游关系，可以打开[视觉元素库](http://127.0.0.1:5080/visuals.html)，里面有单独准备的演示数据。

### 不熟悉命令行，也可以请 AI 协助

如果使用的编程助手可以读取本机文件并运行命令，可以在项目目录中把下面这段话发给它。先用示例配置打开网页即可，不需要把数据库密码交给助手。

```text
请帮我在这台电脑上运行 LetheWake，先用仓库里的示例配置了解项目。

请阅读 README.zh-CN.md 和 global.json，检查当前目录和 .NET SDK 版本。
编译 LetheWake.slnx 的 Release 版本，用本地配置副本启动网页控制台。
如果已有个人配置，请保留原文件，另外创建一份演示配置。
请确认网页能列出工单和库存两条示例管道，再运行 README.zh-CN.md 中的全量和增量同步测试。
这次不连接业务库，也不执行真实写入。请告诉我访问地址、测试结果，以及怎样停止和重新启动服务。
```

### 常见启动问题

| 看到的情况 | 可以先检查什么 |
| --- | --- |
| 找不到 `dotnet`，或者提示没有匹配的 SDK | 重新打开终端，在项目目录运行 `dotnet --list-sdks`，对照 `global.json` 检查已安装的版本。 |
| 还原 NuGet 包失败 | 查看第一条还原错误，检查包源和网络。还原成功后再编译。 |
| 提示找不到程序或配置文件 | 确认已经使用 `-c Release` 编译，当前目录下有 `configs/local.demo.json`。 |
| 浏览器无法访问，或端口已被占用 | 查看启动窗口中实际显示的地址。若 5080 已占用，把启动命令和浏览器地址中的端口一起改成 5081。 |
| 网页能打开，但没有记录或心跳 | Web 和定时同步程序分别运行。只打开网页不会自动同步表，也不会启动守护进程。 |
| 能看到表名，点开样本或宽表详情却报错 | 列表里的名称来自配置文件。读取源表样本和预览宽表结果需要连接对应数据库。 |

<a name="connections"></a>

## 连接管理与数据库准备

**第一次看到三条红色的 `missing_secret_env` 时，Web 已经启动成功。** 示例里有两条读取连接和一个写入目标，名称指向环境变量。只看页面或跑上面的离线测试可以跳过这一步。要连接真实数据，先用测试库和 `configs/local.demo.json` 副本。

### 从网页配置

1. 在运行 Web 的电脑上打开 `http://127.0.0.1:5080/`，点击右上角 **连接管理**，也可在 **测连通** 后点击缺凭据的 **配置连接**。远程访问和禁止编辑时，此编辑器不可用。
2. 用示例时直接编辑 `mes_oracle` 或 `wms_mysql`，再编辑 `Doris`。如果只用一种源，只需配置要运行的那条管道和目标。总览仍会检查所有已配置连接，未使用的示例可能继续报错。执行前按管道名选择单表。
3. 选择 **本机加密保存**，按下表填入实际参数和密码。点击 **测试连接** 可以先验证草稿。测试不会保存配置或同步数据。点击 **保存连接** 并确认，再打开这条连接，选择 **保留现有凭据** 复测。更换登录信息时重新填写，原密码不会回显。
4. 在 **同步管道 → 管道详情** 检查结构和预览。连接成功只说明登录探测通过。表读取、目标写入、分区替换和视图刷新权限要分别核对。

| 连接 | 表单示例 | 需要替换的内容 |
| --- | --- | --- |
| Oracle | `oracle.example.com`、`1521`、`ORCLPDB1`、`mes_ro` | 默认填写 Service Name。仅 DBA 提供 SID 时勾选 **使用 SID**。`MES` 是表所属 schema，在管道里配置 |
| MySQL | `mysql.example.com`、`3306`、`wms`、`wms_ro` | 数据库名决定未指定 schema 时的默认库，端口以实际部署为准 |
| Doris | 查询主机 `fe.example.com`、查询端口 `9030`、FE HTTP 地址 `http://fe.example.com:8030`、库 `ods_mfg`、专用写入账户 | 替换示例 IP 和用户。多个 FE 地址用英文逗号分隔。确认 Stream Load 所需的 BE 地址可达，直连 BE 时另核对 `BeHttpEndpoints` |

| Oracle 连接 | MySQL 连接 |
| :---: | :---: |
| [![配置 Oracle 服务名和登录信息](docs/screenshots/connections.jpg)](docs/screenshots/connections.jpg) | [![配置 MySQL 库名和登录信息](docs/screenshots/mysql.jpg)](docs/screenshots/mysql.jpg) |

本机保存会在配置的 `ConnectionStringEnv` 或 `PasswordEnv` 中写入 `LETHEWAKE_LOCAL_` 开头的引用。LetheWake 从运行账户的本地应用数据目录读取加密记录，系统环境变量保持不变。请使用同一台机器、同一操作系统账户和同一份配置运行 Web、CLI 和守护进程。可在启动前统一指定绝对路径 `LETHEWAKE_CREDENTIAL_HOME`。妥善保护该目录及密钥，不要提交或共享。换机器或账户后需要重新绑定。使用共享机器、容器或不同服务账户时建议由部署方提供环境变量。

### 使用已有 ENV

源端变量的值是**完整连接字符串**，Doris 变量的值是**密码**。在「使用环境变量」中只填变量名。用 Windows PowerShell 5.1 时，在仓库根目录的同一个窗口中依次运行下面的命令。提示输入时填写实际值，示例仅说明格式。已有 Web 进程需先按 `Ctrl+C` 停止，再从设置了变量的窗口启动。只用一种源时可以跳过另一条。

| 变量名 | 输入格式 |
| --- | --- |
| `MES_ORACLE_CONN` | `User Id=mes_ro;Password=<password>;Data Source=oracle.example.com:1521/ORCLPDB1;` |
| `WMS_MYSQL_CONN` | `Server=mysql.example.com;Port=3306;Database=wms;User ID=wms_ro;Password=<password>;` |
| `DORIS_PASSWORD` | 只输入 Doris 账户密码 |

```powershell
$env:MES_ORACLE_CONN = (Get-Credential -UserName 'MES_ORACLE_CONN' -Message 'Paste the full Oracle connection string into the password field').GetNetworkCredential().Password
$env:WMS_MYSQL_CONN = (Get-Credential -UserName 'WMS_MYSQL_CONN' -Message 'Paste the full MySQL connection string into the password field').GetNetworkCredential().Password
$env:DORIS_PASSWORD = (Get-Credential -UserName 'DORIS_PASSWORD' -Message 'Enter the Doris password').GetNetworkCredential().Password
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

这些变量只对当前 PowerShell 及之后从它启动的子进程生效。其他终端、Windows 服务及 Linux 守护进程需要单独配置并重启。Linux 环境文件见[部署说明](#deployment)。Doris 的查询与 HTTP 地址仍需单独填写。不要把真实连接串或密码贴进工单、截图或仓库。

### Oracle 端如何配合

请 DBA 确认数据库服务名、监听地址、端口、schema 和表名，并允许 Web 或同步服务所在主机连接。下例假设专用账户 `MES_RO` 已存在，由具备相应授权的 DBA 在正确的 PDB 中执行。按真实对象替换名称。

```sql
GRANT CREATE SESSION TO MES_RO;
GRANT SELECT ON MES.WORK_ORDER TO MES_RO;
```

- **普通全量和时间增量**。默认 `UpdateTime` 无需创建物化视图日志。确认 `MES.WORK_ORDER` 有稳定主键 `ORDER_ID`、不可变分区时间 `CREATE_TIME` 和每次修改都会更新的 `UPDATE_TIME`。示例还读取 `PRODUCT_ID`、`LINE_ID`、`QTY`、`STATUS`。列名按实际大小写填写。用同步账户验证表结构、主键元数据和样本可读。按实际负载评估更新时间列索引。
- **可选的 OracleMlog**。需要捕获物理删除时，先由 DBA 检查现有物化视图日志及其使用者。按后文的 [Oracle 日志设置](#oracle-mlog) 核对主键、序列和额外分区列，在管道指定真实日志表名。跨 schema 时还需授予同步账户对该日志表的读取权限。保持自动清理关闭，不要给普通时间增量账户授予删除权限。详见 [Oracle 日志文档](https://docs.oracle.com/en/database/oracle/oracle-database/19/sqlrf/CREATE-MATERIALIZED-VIEW-LOG.html)。

### MySQL 端如何配合

请 DBA 确认端口和库名，为实际同步主机准备专用账户。下例假设账户已存在，`sync-host.example.com` 代表 MySQL 中登记的客户端主机部分。请使用实际的账户和主机组合。

```sql
GRANT SELECT ON `wms`.`inventory_log` TO 'wms_ro'@'sync-host.example.com';
```

- 以同步账户确认 `wms.inventory_log` 可读、列与主键元数据可见。示例列为 `id`、`create_time`、`update_time`、`warehouse_id`、`sku_code`、`delta_qty`。`id` 为主键，`create_time` 保持不变，业务写入方负责每次更新 `update_time`。
- 当前 MySQL 使用时间增量，无需开启 binlog 或授予复制权限。示例回溯 120 秒。根据事务延迟调整 `LookbackSeconds`，统一时区并检查时间精度。物理删除或未更新时间的修改依靠按日巡检发现。参见 [MySQL 授权文档](https://dev.mysql.com/doc/refman/8.4/en/grant.html)。

两种源都建议先用测试表做全量，再修改一行并更新时间，执行一次增量，在 Doris 对照该行。最后运行只读巡检，确认没有遗漏。若使用自己的表，先修改表名、列映射、校验列、目标表及下游配置，详见[同步自己的表](#sync-table)。

<a name="plugins"></a>

## 如何开发自己的插件

假设你想接入一种新的数据源，或者在写入以前，把不同业务系统里的状态码统一成同一种写法。源端读取、逐行转换和目标写入可以分开实现。现有的 Oracle、MySQL 和 Doris 连接器跟随宿主一起发布，**原来的配置可以继续用，首次启动也不需要准备插件目录。**

建议先跑一次[文件同步示例](samples/plugins/lethewake.v2.json)。这个例子只需要本机文件，不依赖任何业务库。按照 [SDK 教程](docs/plugins/SDK.md)准备本地 NuGet 包和模板后，可以在仓库外创建三个独立项目。

| 模板 | 示例 | 可以观察到什么 |
| --- | --- | --- |
| `lethewake-source` | [订单文件源](samples/plugins/Example.Orders/) | 从 NDJSON 逐行读取订单，记住已经处理的文件范围。 |
| `lethewake-transform` | [状态码转换](samples/plugins/Example.Status/) | 将 `N`、`P`、`S` 分别转换成 `new`、`paid`、`shipped`。 |
| `lethewake-sink` | [本地账本](samples/plugins/Example.Audit/) | 按订单号保存结果，遇到中断时可以查询原批次的写入凭据。 |

第一次全量同步写入 5 张订单。追加另外 2 张后，执行一次增量同步，账本里应该有 7 张订单。再执行一次，没有新数据，账本仍然只有 7 张。你也可以在网页里配置这条管道，先预览转换结果，再执行同步。

**插件需要由部署方明确启用。** 将包的版本和摘要写入启用清单，重启宿主后生效。插件与宿主共用进程，请只加载受信任的本地包。旧配置迁移、操作命令、兼容范围和回退步骤见[插件使用与运维](docs/plugins/OPERATIONS.md)。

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

<a name="screenshots"></a>

## 网页里可以做什么

下面几张截图使用同一组模拟数据，点击图片可以查看原图。

| 同步管道 | 分区巡检 |
| :---: | :---: |
| [![同步管道列表，显示 6 条 Oracle 和 MySQL 管道的写入行数、执行状态和巡检结果](docs/screenshots/pipelines.jpg)](docs/screenshots/pipelines.jpg) | [![工单表的巡检记录，12 月 11 日相差 47 行，12 月 10 日已补数待复核](docs/screenshots/inspections.jpg)](docs/screenshots/inspections.jpg) |

| 宽表视图 | SVG 视觉元素库 |
| :---: | :---: |
| [![工单生产明细宽表的两张上游表、巡检状态和结果样本](docs/screenshots/wide-table.jpg)](docs/screenshots/wide-table.jpg) | [![控制台使用的品牌字标、任务状态、分区和数据同步图标](docs/screenshots/visuals.jpg)](docs/screenshots/visuals.jpg) |

1. 在**运行总览**中选择一张表，查看源端、Doris 和下游宽表的关系，按日期查看两边的行数和校验结果。
2. 在**同步管道**中添加或编辑表配置，查看源表结构、样本和建议的 Doris 建表语句。
3. 对选中的表执行全量、增量或只读巡检。发现差异时，先核对目标表和日期，再决定是否对当天补数。
4. 在**宽表视图**中查看上游表和 SQL，部署、刷新物化视图，或执行已经配置好的 Doris 脚本。
5. 从右上角打开任务、日志和配置，查看执行进度、取消任务、检查守护进程当前使用的配置版本。
6. 从页脚打开 [SVG 视觉元素库](http://127.0.0.1:5080/visuals.html)，按用途查找和下载控制台使用的图标。图标、链路和分区图分别见 [symbols.svg](src/LetheWake.Host.Web/wwwroot/symbols.svg)、[visuals.js](src/LetheWake.Host.Web/wwwroot/visuals.js) 和 [visuals.css](src/LetheWake.Host.Web/wwwroot/visuals.css)。

控制台支持中文和英文，可以切换浅色和深色主题。页面资源随程序一起提供。**打开总览和查看管道列表不需要连接业务库。** 连接检测、读取表结构和样本、预览宽表结果以及执行同步时，程序会访问对应的数据库。

<a name="sync-table"></a>

## 如何把自己的表同步到 Doris

建议先拿一张可以重新生成的测试表试用。下面用示例中的工单表说明。一张表从哪里读、往哪里写、按什么方式同步，这些设置合在一起就是一条“管道”。

| 示例中的名称 | 在哪里使用 |
| --- | --- |
| `MES.WORK_ORDER` | 在 Oracle 中读取的源表 |
| `ods_mes_work_order` | 在 Doris 中接收数据的目标表 |
| `mes_work_order` | 在网页上选择管道，或在命令行填写 `--table` 时使用的名称 |

**已经在用旧版本的用户，请先阅读[升级和回退说明](deploy/UPGRADE.md)。** 新版会同时核对管道标识和表的映射。旧配置里的名称相同，并不能说明进度可以直接沿用。

1. **准备配置和连接。** 另外复制一份 [lethewake.sample.json](configs/lethewake.sample.json)，保留要试用的表和对应的数据源。示例中的连接串和 Doris 密码通过环境变量提供。只使用 Oracle 时，可以删去副本中的 MySQL 表和数据源，`check` 会检查配置里的所有数据源。
2. **确认哪几列能确定一条记录。** 示例中用 `ORDER_ID` 标识工单，用创建时间 `CREATE_TIME` 按天分区，所以 Doris 里完整的键是 `(ORDER_ID, CREATE_TIME)`。请使用创建后不会再变化的分区列，`UPDATE_TIME` 留作读取增量使用。
3. **确定要核对的内容。** 示例用 `QTY` 核对产量，用 `ORDER_ID` 和 `STATUS` 计算校验值。如果你关心的是手工修改过的其他字段，也要把相应的字段加入 `ChecksumColumns`。
4. **查看样本并建表。** 在管道详情里检查列、日期、中文和小数精度，查看生成的建表语句，再到 Doris 中创建目标表。可以参考[工单表及异步物化视图示例](configs/doris-4.0-ddl-template.sql)。如果只试同步一张表，先在配置副本中清空 `DownstreamMaterializedViews` 和 `WideTables`，等建好视图再接入。
5. **先执行一次全量同步。** 全量完成后，修改测试库里的一张工单，同时更新它的 `UPDATE_TIME`，再执行增量同步。到 Doris 中检查这张工单，确认修改后的内容已经写入。
6. **试一次只读巡检。** 在测试库里选择最近几天创建的工单，只修改 `STATUS`，保留原来的 `UPDATE_TIME`。如果只读巡检报告了这一天的差异，可以在当天的差异行点击“补数”，确认日期后重建该分区，再做一次巡检，检查这条差异是否已经消失。

**全量同步会按完整的键写入数据，目标表里多出来的行仍可能保留。** 如果源表里已经删除了一条记录，可以通过按日巡检找出差异，再重建对应分区。没有分区列的表会跳过按日巡检，需要另行核对。

### 也可以用命令行操作

下面以 Bash 为例，假设已经把发布后的 `lethewake` 放到 `PATH` 中，并加载好连接环境变量。从源码运行时，可以把开头的 `lethewake` 换成 `dotnet run --project src/LetheWake.Host.Cli -c Release --no-build --`，配置文件请填写绝对路径。

```bash
CFG=/etc/lethewake/lethewake.json
TABLE=mes_work_order

lethewake check --config "$CFG"
lethewake describe --config "$CFG" --table "$TABLE" --ddl
lethewake preview --config "$CFG" --table "$TABLE" --limit 20
```

`describe --ddl` 只会把建表语句打印出来。确认目标表已经创建好，再按需分别执行下面的命令。

```bash
lethewake sync-full --config "$CFG" --table "$TABLE"
lethewake sync-inc --config "$CFG" --table "$TABLE"
lethewake inspect --config "$CFG" --table "$TABLE" --no-heal
lethewake pending --config "$CFG" --table "$TABLE"
```

`inspect --no-heal` 只检查差异。命令执行成功时也可能有不一致或跳过的分区，请看报告里的具体日期和原因。`pending` 可以查看未导入的旧进度、等待核实的写入批次和还没有完成的后续操作。

## 同步过程中会发生什么

下面是当前版本的数据流。业务数据写入 Doris，SQLite 单独记录每批数据处理到了哪里。

```mermaid
flowchart LR
    O[Oracle] --> L[LetheWake]
    M[MySQL] --> L
    L -->|Stream Load| D[Doris 基表]
    D --> V[物化视图与宽表]
    L <-->|批次与进度| S[(SQLite)]
```

一张表可以分成很多批写入。假设前面几批都写完了，最后一批发送后网络断开，这时程序还不知道 Doris 有没有收到最后一批。每批发送前，LetheWake 都会记录这批数据的标签、范围、行数和摘要。下次运行时，程序会按原来的标签查询结果。即使 Doris 已经返回 `VISIBLE`，如果还核实不了写入行数，程序也会保留原来的同步进度。

所有批次都已可见、行数吻合且没有过滤行后，程序会把新的同步进度、源端确认和下游刷新待办一起写入本机的 SQLite。假如这时程序退出了，下次启动同步时还会继续处理未完成的操作。多步 SQL 脚本执行到一半时，已经执行过的部分可能会产生重复结果，这种情况需要人工核实。

修复分区时，程序先把当天的数据写进临时分区，核对临时分区和源端数据，确认一致后再替换正式分区。替换完成后还会重新检查正式分区。页面会保留修复前的差异，方便对照复核结果。

## 仓库里包含什么

| 内容 | 用途 |
| --- | --- |
| [命令行和守护进程](src/LetheWake.Host.Cli/) | 单次执行同步、预览、巡检，也可以定时运行 |
| [网页控制台](src/LetheWake.Host.Web/) | 在浏览器中管理管道、查看差异和执行任务，前端使用原生 JavaScript 模块 |
| [独立监控程序](src/LetheWake.Host.Watchdog/) | 读取心跳和任务进展，在主进程退出或长时间没有进展时告警 |
| [数据结构和接口](src/LetheWake.Contracts/) | 定义源表、读取范围、同步进度、批次回执和恢复记录 |
| [同步引擎](src/LetheWake.Core/) | 负责分片读写、对账、恢复和下游联动 |
| [数据库适配器](src/Adapters/) | 连接 Oracle、MySQL、Doris 和本机 SQLite |
| [插件宿主](src/LetheWake.PluginHost/) · [SDK](sdk/) | 加载已启用的包、隔离依赖，提供开发模板和合约测试 |
| [测试代码](tests/LetheWake.Tests/) | 包含模拟源库、Doris 回执、分区修复和[进程重启测试](tests/LetheWake.RecoveryProbe/) |

## 想了解实现，可以从哪里开始

如果想看一次全量同步怎样接到增量同步，可以打开 [SyncEngineServiceTests.cs](tests/LetheWake.Tests/SyncEngineServiceTests.cs) 中第一个测试，在 [RunTableSyncAsync](src/LetheWake.Core/SyncEngineService.cs) 打一个断点。前面运行的 5 行工单示例就是这个测试。代码中经常出现的 `watermark` 指上一次已经确认的同步位置，可以是时间，也可以是日志序号。

如果主要想修改页面，从 [index.html](src/LetheWake.Host.Web/wwwroot/index.html) 和 [app.js](src/LetheWake.Host.Web/wwwroot/app.js) 开始看。比如同一天两边行数相同，为什么总览仍然提示有差异，可以对照 [model.js](src/LetheWake.Host.Web/wwwroot/model.js) 和[前端测试](tests/web-console.test.mjs)。中英文文案在 [Localization](src/LetheWake.Core/Localization/) 中统一维护。

如果想接入新的源库，可以先看 [`ISourceAdapter`](src/LetheWake.Contracts/Interfaces.cs) 和 [MySQL 的实现](src/Adapters/LetheWake.Sources.MySql/MySqlSourceAdapter.cs)。数据库驱动和连接逻辑放在适配器里。同步引擎只依赖 Contracts，通过 `SplitSpec` 描述要读取的范围，具体 SQL 由 [Translation](src/LetheWake.Core/Translation/) 中的方言生成器输出。依赖关系和 SQL 的范围有专门的[架构测试](tests/LetheWake.Tests/ArchitectureTests.cs)。

开发外置组件时，从[共享接口](src/LetheWake.Contracts/Plugins/V1/PluginContracts.cs)和[可选能力](src/LetheWake.Contracts/Plugins/V1/OptionalCapabilities.cs)开始。写入端通过 `ISinkConnector` 提供批次编码、写入和原标签查证。已有的 [`IDorisSink`](src/LetheWake.Contracts/Interfaces.cs) 仍可注入。一个目标能接收数据，并不意味着它支持原子替换分区或刷新物化视图。网页和命令行会按实际能力判断哪些操作可用。

<details>
<summary>举个例子，工单数量和产量都一样，程序怎么发现状态变了？</summary>

假设源端与 Doris 各有 100 张工单，总产量都是 500，但包含工单状态的哈希不同。把下面的方法加入 [`PartitionDifferTests`](tests/LetheWake.Tests/PartitionDifferTests.cs) 类，就可以试试这种情况。

```csharp
[Fact]
public void Diff_DetectsChangedStatusWhenTotalsMatch()
{
    var day = new DateOnly(2026, 12, 1);
    var source = new PartitionFingerprint(day, 100, 500m, HashChecksum: 101);
    var target = new PartitionFingerprint(day, 100, 500m, HashChecksum: 102);

    var diff = Assert.Single(PartitionDiffer.Diff([source], [target]));

    Assert.Equal(day, diff.PartitionDay);
    Assert.Equal("HashChecksumMismatch", diff.Reason);
}
```

```bash
dotnet test tests/LetheWake.Tests -c Release --filter "FullyQualifiedName~PartitionDifferTests"
```

加上这个用例后，预期有 **2 个测试通过**。`101` 和 `102` 代表两边已经算好的哈希。把两者改成相同的值再运行，`Assert.Single` 就会失败，因为没有检测到差异。恢复原值后测试会再次通过。

想追到哈希的来源，可以从[示例配置](configs/lethewake.sample.json)中的 `ChecksumColumns` 读到[分区指纹 SQL 生成器](src/LetheWake.Core/Translation/FingerprintSqlWriter.cs)。

</details>

<details>
<summary>按功能查找对应的实现和测试</summary>

| 想了解什么 | 实现 | 配套测试 |
| --- | --- | --- |
| 换了目标表，为什么要重新初始化？ | [管道身份与映射](src/LetheWake.Core/Planning/TablePlan.cs) | [PipelineStateTests](tests/LetheWake.Tests/PipelineStateTests.cs) |
| 一批写完，另一批还在执行，会发生什么？ | [批次传输与确认](src/LetheWake.Core/Pipeline/TransferPipeline.cs) | [BatchSafetyTests](tests/LetheWake.Tests/BatchSafetyTests.cs) |
| 怎样发现工单状态悄悄变了？ | [分区差异判断](src/LetheWake.Core/PartitionDiffer.cs) | [PartitionDifferTests](tests/LetheWake.Tests/PartitionDifferTests.cs) |
| 替换分区时断线了，如何恢复？ | [分区修复](src/LetheWake.Core/Reconciliation/PartitionRepair.cs) | [PartitionRecoveryTests](tests/LetheWake.Tests/PartitionRecoveryTests.cs) |
| 基表已写入，刷新视图前进程退出了怎么办？ | [持久化待办与补偿](src/LetheWake.Core/Recovery/DownstreamWork.cs) | [ProcessRecoveryTests](tests/LetheWake.Tests/ProcessRecoveryTests.cs) |
| 在哪里修改控制台的差异展示？ | [前端状态判断](src/LetheWake.Host.Web/wwwroot/model.js) · [总览](src/LetheWake.Host.Web/wwwroot/overview.js) | [Web 控制台测试](tests/web-console.test.mjs) |

</details>

### 如何运行测试

前面的同步示例只运行了一个测试。需要检查整个项目时，在源码目录中运行下面两条命令。部分 .NET 测试会在本机临时启动 HTTP 服务。网页测试需要 Node.js，直接运行即可，不需要安装 npm 包。

```bash
dotnet test LetheWake.slnx -c Release
node --test tests/web-console.test.mjs
```

如果想了解程序在写入后突然退出会怎么样，可以看[进程恢复测试](tests/LetheWake.Tests/ProcessRecoveryTests.cs)。测试会在指定步骤结束专门启动的子进程，再用同一份 SQLite 状态库重新启动。远端写入和刷新结果由测试程序模拟。

<details>
<summary>使用 Docker 在本机启动 MySQL 8.4 和 Doris 4.1.3</summary>

仓库提供了[本地 Docker Compose 配置](deploy/docker-compose.synthetic.yml)。它只启动两个数据库服务。试跑真实同步还需建表、准备样本数据并调整连接地址。默认映射端口为 MySQL `13306`、Doris FE HTTP `18030`、BE HTTP `18040` 和查询端口 `19030`。

```bash
docker compose -f deploy/docker-compose.synthetic.yml up -d
```

</details>

<a name="deployment"></a>

## 部署和日常使用

如果只在本机偶尔同步一次，直接用前面的命令即可。需要长期定时运行时，再单独启动守护进程。沿用前面 Bash 里的配置文件路径和管道名称，下面的命令把增量同步间隔设为 60 秒，巡检间隔设为 30 分钟。

```bash
lethewake daemon --config "$CFG" --table "$TABLE" --interval-seconds 60 --inspect-minutes 30
```

省略 `--table` 会处理配置中的所有表，请先逐表完成初始化。`HotWindowDays` 默认检查包含今天在内的 7 天。需要轮流检查更早的数据时，填写 `ColdStartDay` 和每轮检查的天数 `ColdDaysPerRun`。检查到最近的日期后，会从原来的起点重新开始。

使用控制台和守护进程管理同一批表时，请让两个程序读取同一份配置，并把 `StateDbPath` 和 `Logging.LogDirectory` 填写成绝对路径。共享状态目录的进程可以避免同时写入同一张目标表，使用独立状态目录的两台机器无法通过这把锁协调写入。

在页面上保存配置后，守护进程会在下一轮开始时检查新版本。如果修改了项目名、状态库路径、心跳路径或日志设置，请按页面提示重启。

**第一次接入自己的库时，建议先保留只读巡检和源日志。** 确认补数结果符合预期后，再考虑启用自动修复。下面各项可以单独展开查看。已有环境的迁移、回放和回退步骤见[升级指南](deploy/UPGRADE.md)。

<details>
<summary>连接配置和第一次同步的起点</summary>

| 配置项 | 如何填写 |
| --- | --- |
| `Sources` | Oracle 和 MySQL 分别通过 `MES_ORACLE_CONN`、`WMS_MYSQL_CONN` 读取连接串。`check` 会检查配置中的所有源。 |
| `Doris` | 填写 FE HTTP 地址、查询主机和端口、库名及专用账号。密码通过 `DORIS_PASSWORD` 提供。直连 BE 时还需填写 `BeHttpEndpoints`，保留 FE 地址供查证。 |
| `ProjectName`、`PipelineId` | 选定后保持稳定。改展示名时保留原 ID。多个地址指向同一实例时，明确配置源 `InstanceId` 和目标 `ClusterId`。 |
| `Limits` | 在同一状态目录内协调并发管道数、单源读取和写入并发。缓冲预算按批量估算，实际内存还包括驱动、压缩和运行时开销。 |
| `PrimaryKeys`、`PartitionColumn` | 使用可证明唯一的键。按天分区时选不可变的创建时间，并纳入实际投影。示例完整目标键为 `(ORDER_ID, CREATE_TIME)`。 |
| `Columns`、`UpdateTimeColumn` | 空列清单会探测全部列。指定投影时需包含完整键，按时间增量还需包含更新时间列。 |
| `ChecksumColumns`、`ChecksumNumericColumn` | 选择能识别业务变化的列。非空分区修复至少需要一种校验值。只比较行数无法发现等行数改值。 |
| `DownstreamMaterializedViews`、`WideTables` | 首次只验证基表时，清空尚未部署的下游引用和对应宽表配置。联动前先在 Doris 创建并核对目标视图。 |

源账号需要读表和读取相关元数据的权限。Oracle 可使用 `ROWID` 物理块分片，字典权限不足时依次尝试时间区间、数值主键区间或全表扫描。Doris 账号按用途配置导入、查询、分区操作和视图权限。

`Initialization` 只在没有兼容进度时生效。成功完成的空表全量也会记录起点。

| 策略 | 适用情况 |
| --- | --- |
| `RequireFull` | 默认。先执行 `sync-full`，再启动增量。 |
| `FromTime` | 已有历史数据，使用带时区偏移的 `InitialTime` 指定时间起点。 |
| `FromNow` | 只接收从首次捕获的源库时间开始的变化。重启后沿用已保存的起点。 |
| `FromSequence` | Oracle 日志增量。`InitialSequence` 是已处理的最后序号，从其后开始读取。 |

</details>

<a name="oracle-mlog"></a>

<details>
<summary>Oracle 变更日志与删除处理</summary>

`UpdateTime` 适合每次变更都可靠更新同一时间列的表。回溯窗口之外的迟交事务、未更新时间的人工改数和物理删除可能漏过，需通过历史巡检或日志补足。

`OracleMlog` 按序号有界读取日志，按完整目标键处理更新和删除。假设源主键为 `ORDER_ID`，`CREATE_TIME` 是主键之外的不可变分区列，可由 DBA 核对后创建以下日志。

```sql
CREATE MATERIALIZED VIEW LOG ON MES.WORK_ORDER
WITH PRIMARY KEY, SEQUENCE (CREATE_TIME) INCLUDING NEW VALUES;
```

设置 `OracleMlogTable` 并核实已消费序号。长事务、回滚和跨表取号可能产生序号缺口，遇到缺口会暂停推进和清理。只有确认日志独占且可以回放后，才考虑同时开启 `DedicatedOracleMlog` 和 `PurgeOracleMlogAfterSync`。详见[日志试点与回退条件](deploy/UPGRADE.md)。

</details>

<details>
<summary>发布程序、Linux 服务与 Windows 托管</summary>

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
| `/etc/lethewake/lethewake.json` | 由[示例配置](configs/lethewake.sample.json)复制并调整 |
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

**启用 systemd 前，先完成配置内所有表的初始化，停止手动运行的守护进程。** [主服务](deploy/lethewake.service)没有限定单表，使用 60 秒同步间隔和 30 分钟巡检间隔。以下命令在含 `deploy/` 的目录执行。

```bash
sudo cp deploy/lethewake.service deploy/lethewake-notify@.service \
  deploy/lethewake-watchdog.service deploy/lethewake-watchdog.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now lethewake.service lethewake-watchdog.timer
sudo systemctl status lethewake.service
sudo systemctl list-timers lethewake-watchdog.timer
sudo journalctl -u lethewake.service -f
```

[定时器](deploy/lethewake-watchdog.timer)每分钟触发一次[独立检查](deploy/lethewake-watchdog.service)。[故障通知单元](deploy/lethewake-notify@.service)在主服务进入失败状态时读取最近 30 行服务日志并调用 `notify-crash`。这些单元不包含 Web 服务。

### Windows

把发布参数中的 `linux-x64` 换为 `win-x64`，并使用单独的输出目录。通过任务计划程序或 NSSM 托管常驻进程。[install-windows-service.ps1](deploy/install-windows-service.ps1) 只检查可执行文件并打印建议命令，实际注册由托管工具完成。

```powershell
C:\opt\lethewake\lethewake.exe daemon --config C:\opt\lethewake\lethewake.json --interval-seconds 60 --inspect-minutes 30
```

</details>

<details>
<summary>CLI、Watchdog 命令与 Web API</summary>

### CLI 和 Watchdog

CLI 可加 `--lang zh-CN` 或 `--lang en-US`。退出码 `0` 表示执行成功，`1` 表示执行失败，`2` 表示参数或配置错误，`130` 表示取消。**巡检成功仍可能有差异或跳过项**，应读取报告中的差异数和复核结果。

```text
lethewake check          --config <路径>
lethewake describe       --config <路径> [--table <表名>] [--ddl]
lethewake preview        --config <路径> [--table <表名>] [--limit 20]
lethewake sync-full      --config <路径> [--table <表名>]
lethewake sync-inc       --config <路径> [--table <表名>]
lethewake inspect        --config <路径> [--table <表名>] [--no-heal | --heal]
lethewake pending        --config <路径> [--table <表名>]
lethewake confirm-script --config <路径> --table <表名> --operation <操作ID> --mapping <映射指纹> --confirm-applied
lethewake daemon         --config <路径> [--table <表名>] [--interval-seconds 60] [--inspect-minutes 30]

lethewake-watchdog check        --config <路径>
lethewake-watchdog daemon       --config <路径> [--interval-seconds 60]
lethewake-watchdog notify-crash --config <路径> [--unit lethewake.service] [--reason <原因>] [--log-tail-lines 30]
```

### Web API

下表列出通用接口和 V1 示例配置的管理接口。V2 配置使用 `/api/v2/connections`、`/api/v2/pipelines` 和 `/api/v2/wide-tables` 管理连接、管道和宽表。修改资源前，先通过 `GET /api/plugins` 获取当前版本，请求时带上 `If-Match: "<configVersion>"` 和 `X-Catalog-Version: <catalogVersion>`。

使用外置插件或转换步骤时，调用原有表和任务接口需带上 `X-LetheWake-Format: 2`。网页控制台会自动发送这个请求头。详见 [V2 接口说明](docs/plugins/OPERATIONS.md#web-api)。

| 用途 | 接口 |
| --- | --- |
| 总览与配置 | `GET /api/overview`、`GET /api/config/sanitized` |
| 连通性、监控与告警 | `POST /api/check`、`POST /api/watchdog/check`、`POST /api/alerts/test` |
| 管道管理（V1 写操作） | `GET /api/tables`、`POST /api/tables`、`PUT /api/tables/{name}`、`DELETE /api/tables/{name}` |
| 结构与样本 | `GET /api/tables/{name}/describe`、`GET /api/tables/{name}/preview` |
| 后台任务 | `POST /api/tasks/run`、`GET /api/tasks`、`POST /api/tasks/{taskId}/cancel` |
| 人工确认 | `POST /api/tables/{name}/pending/{id}/confirm-script`，请求体为 `{"mappingHash":"<当前映射指纹>","confirmedApplied":true}` |
| 同步和巡检历史 | `GET /api/history/sync?onlyFailed=true`、`GET /api/history/inspect?onlyMismatch=true`，均支持 `table` 和 `limit` |
| 日志 | `GET /api/logs`，支持 `source`、`level`、`search` 和 `lines` |
| 宽表管理（V1 写操作） | `GET /api/wide-tables`、`POST /api/wide-tables`、`PUT /api/wide-tables/{name}`、`DELETE /api/wide-tables/{name}` |
| 宽表定义与预览 | `GET /api/wide-tables/{name}/ddl`、`GET /api/wide-tables/{name}/preview` |
| 部署与执行 | `POST /api/wide-tables/{name}/deploy`、`POST /api/wide-tables/{name}/run` |
| 宽表状态与历史 | `GET /api/wide-tables/doris-status`、`GET /api/history/wide-tables?name={name}` |

向 `POST /api/tasks/run` 提交单表只读巡检的请求体如下。返回 `202` 表示任务已受理，完成情况通过 `GET /api/tasks` 查询。

```json
{
  "action": "inspect-readonly",
  "tableName": "mes_work_order"
}
```

</details>

<details>
<summary>按错误码排查同步与恢复问题</summary>

先执行 `lethewake pending --config <配置路径>` 查看未导入的旧进度、当前映射、未结批次和待办。保留原始标签与状态库，按失败阶段排查。

| 现象或错误码 | 下一步 |
| --- | --- |
| `initialization_required` | 核对当前源和目标。新表先初始化，旧表先查[迁移条件](deploy/UPGRADE.md)。 |
| `load_pending`、`load_count_unverified` | 按原标签核对状态和行数。要从 Doris 历史补查行数，需事先开启 BE 记录、确认 FE 采集和权限，并设置 `Doris.ReadStreamLoadHistory=true`。历史可能延迟到达。 |
| `mapping_has_unfinished_work` | 恢复原配置核实批次和待办，结清后再变更映射。 |
| `manual_review_required` | 逐条核实下游脚本是否完整应用。仅在确认后执行 `confirm-script`，该操作只登记结果。 |
| `target_busy`、`budget_busy` | 查看同一状态目录内的任务，等待占用者完成。锁文件会保留，不能根据文件存在与否判断进程是否仍在运行。 |
| `source_schema_changed` | 用 `describe` 对照列、精度、标度和目标 DDL。修改 `ExpectedSchemaFingerprint` 无法覆盖已有进度中的结构校验。 |
| `mlog_sequence_gap` | 等待未提交事务完成后复查。永久缺口需先对账，确认可回放范围后重建受影响数据。 |
| 有心跳但任务长期不动 | 查看活动表、阶段和最后进展时间。`HeartbeatIntervalSeconds` 默认 10 秒，心跳过期阈值 300 秒，任务无进展阈值 600 秒。 |
| 日期偏移或增量漏数 | 对照源库业务时间、主机时区、时间列精度和回溯窗口。特别检查 Oracle `DATE` 的时间含义。 |

> 回退 SQLite 只能恢复本地进度。远端已写入的行、已替换的分区和已清理的日志需要单独核对。按[回退步骤](deploy/UPGRADE.md)确认可恢复位置后再重启。

</details>

<details>
<summary>性能参考与测试条件</summary>

时间增量、Oracle 日志增量、按日巡检和分区修复已经在本机隔离的 MySQL 8.4、Oracle Free 和 Doris 4.1.3 环境中使用测试数据验证。下面的吞吐量只测量 MySQL 到 Doris 这条路径。

2026-12-13 在同机隔离的 MySQL 8.4 与 Doris 4.1.3 单副本环境测试。全量数据为 1,000 万行、3 列，4 路读取、2 路写入，每批最多 5 万行或 8 MiB，Zstd 压缩，直连 BE。计时覆盖引擎同步，不含造数和结果核验。

| 场景 | 耗时 | 吞吐量 | 单批 PUT P95 | 峰值工作集 |
| --- | ---: | ---: | ---: | ---: |
| 常规全量，两次测量 | 12.24–12.95 秒 | 77.2–81.7 万行/秒 | 139–159 毫秒 | 113.8–114.5 MiB |
| 写端每批额外延迟 100 毫秒 | 20.90 秒 | 47.9 万行/秒 | 218 毫秒 | 112.5 MiB |

双表并发测试每表初始化 10 万行，随后每轮每表更新 5,000 行。600 轮约 9 分钟，轮末未结批次和待办均为 0，两张表最终逐行哈希一致。生产容量需要用实际行宽、网络、并发和副本数重新测量。

</details>

## 许可证

LetheWake 采用 [Apache License 2.0](LICENSE)（`Apache-2.0`）。第三方依赖和独立发布的插件遵循各自的许可证。
