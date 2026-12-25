# LetheWake 隔离数据库验收

## 一亿行同表长稳测试

先构建当前 Release 测试程序集。测试会在独立回环容器中建立 MySQL 和 Doris 实表，请为索引、排序和临时文件预留磁盘与内存。不要和其他隔离套件共用端口。

```powershell
dotnet build LetheWake.slnx -c Release
./tests/Integration/Run-Isolated.ps1 -ConcurrentScale
python tests/Integration/measure_same_table.py artifacts/plugin-migration/live/<本次编号>/current/raw.jsonl
```

先写一行初始化水位，再在两端构造一亿行历史区间，保留一处缺失、一处多余和两处等额反向改值。独立写入器每 200 ms 在同表新键区间追加一行，真实增量引擎开启强制回读。观察器按 40 ms 加查询时间轮询，计算提交确认到首次可见的耗时。历史区间按完整整数主键排序，使用生产查询生成器和 OrderedDiff 比较，另行验证全部新增键和值。该场景不覆盖并发修改历史键、外排序、DG 和跨网段部署。

预热后轮换仅同步（baseline）、连续归并（legacy）、后台归并让行（limited）三种模式。最终方案在增量写入期间让归并等待写入空档，每次最多等待 400 ms。对账时间会随前台负荷上升。可另用 `-ScanHintOnly` 重跑仅限制查询并行度的对照实验，此时 `limited` 表示单条 SELECT 使用一个并行任务，前台读写不变。两种实验应分开报告。每个阶段至少 90 秒，若对账未完成则继续写入直到完成。按提交所在阶段统计，保留每次写入、查询、PUT、同步周期和归并进度。比较每档三轮分位数的中位数，同时检查扫描实际运行窗口。整档或扫描窗口 P95 中位数相对基线增幅超过 10% 时分析工具以非零状态退出。分析前确认运行日志有 PASS、两端校验成功和容器清理完成的记录。

## W6–W8

- `./tests/Integration/Run-Isolated.ps1 -ReplicaBrowser -SkipPerf -DorisVersion 4.0.8` 验证副本、数字精度与控制台对账。指定本机 Playwright 模块路径 PLAYWRIGHT_MODULE。
- 先构建 Release CLI，再单独运行 `./tests/Integration/Run-Isolated.ps1 -ComparisonLoad`。比较相同固定写入速率的独立增量、异表、同表与独立 CLI。记录每轮源提交至目标首次可见的全部样本。观察间隔 40 ms，另加查询时间。任何一档 P95 中位数增幅超过 10% 令验收失败。
- `./tests/Integration/Run-Isolated.ps1 -W5 -SkipPerf -DorisVersion 4.0.8` 附加模拟丢失一次成功回执并重建引擎。用 `-ReplyHistory` 单独运行有历史记录的 4.1.3 对照，检查原标签是否被重复发送。仅在本轮测试 PDB 授予 V_$DATABASE 只读权限。
- `./tests/Integration/Run-Isolated.ps1 -CrossScale` 生成 MySQL 与 Doris 各一亿行，排序流式归并并对照四处错漏。仅限本地合成数据，预留数据库存储空间。使用 `Measure-Comparison.ps1 -Log <comparison.txt>` 独立复算并发延迟。
- Scale.cs 使用两个 SQLite 实表测量有序归并，参数为每侧行数，默认以代码为准。独立于上述 Doris 压测。此结果不能证明实际跨库全链路的规模上限。
- 以上实库脚本独占临时端口，依次执行。真实 DG 需要[独立验收](../../docs/databases/dg-acceptance.zh-CN.md)。

## W5

要在同一隔离环境中额外执行真实浏览器测试，将 `-W5` 替换成 `-ReplicaBrowser`。需要已安装 Chromium 和 Playwright 的 Node 环境；可用 `PLAYWRIGHT_MODULE` 指定本机模块路径。测试按首次发布、增量及回滚、空表确认三个阶段分别重启 Web，截图保存在该轮 current 目录。测试只修改本次创建的合成源表。

先以 Release 构建解决方案。在仓库根目录运行以下命令。仅使用已缓存的官方镜像。每次使用新的临时网络和独立数据库，不能并行运行。4.0.8 使用 `apache/doris:fe-4.0.8` 和 `apache/doris:be-4.0.8`，脚本创建的临时子网来自 10.234.0.0/16，若有地址冲突请停止并调整测试子网。

```powershell
dotnet build LetheWake.slnx -c Release
pwsh -File tests/Integration/Run-Isolated.ps1 -W5 -SkipPerf -DorisVersion 4.0.8
pwsh -File tests/Integration/Run-Isolated.ps1 -W5 -SkipPerf -DorisVersion 4.1.3
```

W5 在 W4 的基础上使用含无序号共享日志的 Oracle Free 表，构造 10 万行，逐个进程调用 CLI。检查独立建表、手动发布、状态重读、迟到插入、更新、物理删除、无变化重跑和回滚。结果在每轮的 current/replica.txt。去掉 `-SkipPerf` 另跑 W4 的 MySQL 百万行对照。不要把 Oracle Free 当作真实 DG。不要将单节点基准用作多副本保证。

## W4

先编译当前版测试项目。使用本地缓存镜像和全新临时容器，命令结束后按本轮标签核对清理。不要指定业务库。默认 4.1.3。仅在本机有对应镜像且确认版本时使用 `-DorisVersion 4.0.8`，该组跳过 Zstd。

```powershell
dotnet build tests/LetheWake.Tests -c Release
pwsh -File tests/Integration/Run-Isolated.ps1 -W4 -Runs 3
pwsh -File tests/Integration/Summarize-W4.ps1 -RunId <日志中的12位运行号>
```

- `-W4 -SkipPerf` 只做 Oracle 无序号 MLOG 与 Doris 影子表实验。Oracle Free 只验证元数据与探测前后日志计数。物理备库角色和复制延迟另用合成事实验证。
- 换表限定在临时库。以表 ID 判定换表结果，保留旧表，重连后检查依赖视图、并发读、回滚、权限、分区和并发写入归属。并发写可能进入被保留的旧表。没有写入隔离和独立对账时不得切换。容量读数仅供参考，实际部署还需验证双份数据、索引、副本及压缩整理空间。
- 使用同一批静态 MySQL 数据，每组预热一次后至少三轮。单进程单轮，新建相同的单副本目标，按 50,000 行或 8 MiB 分批。每轮核对行数、主键和、数量和及每行字段。汇总值为成功轮次中位数和绝对中位差，失败率不含预热。所有阶段可能重叠，不能相加代替总耗时。
- 原始 JSON 保留 CPU 秒、进程峰值工作集、缓冲预留、入队耗时、入队后队列深度采样、编码字节、请求体字节和阶段分位数。HTTP 包含传输与等待，远端耗时来自回执。队列峰值为采样下界。合成数据重复度高，不能用来预测客户网络或生产吞吐。

此目录单独运行，不会在常规单测期间启动 Docker。使用 PowerShell 7.2+、.NET 11 和 Docker 的 Linux 容器模式。宿主需有本地镜像 `mysql:8.4`、`gvenzl/oracle-free:23-slim-faststart` 和 `apache/doris:all-in-one-4.1.3`。脚本不拉取镜像，端口占用时退出。MySQL、Oracle、Doris 仅绑定 `127.0.0.1` 上的 23306、21521、29030、28030、28040。不要并行运行两份脚本。

每次随机创建独立网络和三个 `--rm` 容器，MySQL 与 Oracle 使用进程内随机口令。Doris 沿用该单节点镜像的本地初始账号。专用库只使用脚本生成的测试数据。退出时脚本停止本次创建的容器，移除网络并按本次标签复核。启动阶段和每项验收的输出分别保存在 `artifacts/plugin-migration/live/<运行号>/`。测试前检查磁盘容量，千万行模式会在多个独立表中各写入一千万行。

## 当前版与冻结版

先从仓库根目录编译测试项目。仅验证当前版无需旧程序集。对比模式从 `artifacts/plugin-migration/baseline/Tests` 读取事先冻结的完整 Release 测试输出目录，含数据库驱动和原生 SQLite 运行库。不要把新版本覆盖到这里。两版分别编译同一组夹具，实际加载的程序集哈希记在 `hashes-*.json`。

```powershell
dotnet build tests/LetheWake.Tests -c Release
pwsh -File tests/Integration/Run-Isolated.ps1 -Flavor current -SkipPerf
pwsh -File tests/Integration/Run-Isolated.ps1 -IncludeTransform -Runs 3 -SoakRounds 600 -PauseMs 25
pwsh -File tests/Integration/Run-Isolated.ps1 -Paired -Runs 6 -SoakRounds 0
pwsh -File tests/Integration/Run-Isolated.ps1 -WideStatusCatalog <已启用示例的插件目录> -Runs 3
pwsh -File tests/Integration/Summarize.ps1 -RunId <运行号>
```

- `Live` 逐个比对 MySQL、Oracle 两条时间管道和 MLOG、历史轮巡、全量窗口、专用日志有界清理、长事务与回滚缺口。当前版额外验证两个源的变换链、谓词退出删除、空分区替换及独立源指纹。
- `Delay` 通过真实两阶段提交核对延迟可见，日志分别记录是否观察到 COMMITTED 与 Publish Timeout。`Protocol` 核对重复标签、混合删改、临时分区、视图和历史回执。临时容器启用历史采集并在该项测试期间加快采集，之后恢复镜像默认周期。用 `-SkipHistory` 可单独略过等待历史计数的部分。
- `Perf` 使用 4 读、2 写、5 万行或 8 MiB、Zstd、直连 BE、禁用重试。每种路径先预热，再测独立进程。计时覆盖引擎全量，不含造数及独立结果核验。每轮核对行数、主键及数量和、逐行异常数。开启 `-IncludeTransform` 时另测 QTY 从 INT 到 BIGINT。慢写每次 PUT 额外等待 100 ms。
- `ConcurrentSoak` 每表 10 万行，每轮每表改变 5000 行。检查每轮末未确认批次和待办，最后逐行比较 SHA-256。每次写入额外等待 25 ms。默认轮间隔 650 ms，传入 `-PauseMs 25` 可缩短空闲时间。
- `-Paired` 只比较普通全量的两版。偶数轮基线先跑，奇数轮新版先跑，预热轮不计。避免并行进行其他大负载操作。汇总脚本保留全部单轮读数，以正式轮吞吐、时长、分配量和每轮 PUT P95 的中位数比较，工作集取正式轮峰值中的最大值。报告同时保留运行环境和数据规模，不能直接外推到多副本或真实业务表。
- `-WideStatusCatalog` 只使用当前版及临时 MySQL 和 Doris。指定已显式启用 `example.status` 1.0.0 的 SDK 示例插件根目录，须含 `enabled.json` 和对应版本文件夹。仅复制其锁定条目与包文件，由宿主校验哈希和加载。对 50 万行、12 列的同一合成订单表，轮换无变换、内置字典映射、外置状态映射。每轮在计时外独立逐行核对全部字段，包含微秒、38 位整数、中文、空串与 NULL，分别计算有序行 SHA-256。两种映射结果的哈希必须一致。这是合成数据，未使用真实业务内容或采集生产行宽。
