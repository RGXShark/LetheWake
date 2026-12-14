# LetheWake 隔离数据库验收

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
