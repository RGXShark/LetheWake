# LetheWake

零 JVM、面向 **Oracle (MES) / MySQL (WMS, OA) → Apache Doris 4.0** 的高性能轻量级数据同步、宽表联动与定时巡检自愈引擎（基于 .NET 11 / C#）。

## 设计原则

1. **只同步基表，聚合下沉到 Doris 4.0**：消除 Oracle 物化宽表/存储过程瓶颈，LetheWake 将源库基表高并发同步至 Doris `Unique Key (Merge-on-Write)` ODS 表，提交后自动触发 Doris 4.0 异步物化视图（`REFRESH MATERIALIZED VIEW ... AUTO`）完成分区级增量宽表聚合。
2. **零磁盘落盘流式管道**：Oracle 支持 `ROWID` 物理块并行分片读取（`Oracle.ManagedDataAccess.Core` 纯托管驱动，无需安装 Instant Client），经 `System.Threading.Channels` 有界背压队列、控制字符分隔符（`\x01`/`\x02`）编码和 .NET 11 原生 `ZstandardStream` 压缩后，直接 HTTP Stream Load 灌入 Doris 4.0。
3. **支持旧数据变更与手工 SQL 改数兜底**：
   - 增量模式支持 `UpdateTime`（带回溯窗口）与 `OracleMlog`（消费 `MLOG$_` 变更主键日志，完整覆盖 `INSERT/UPDATE/DELETE`）。
   - 巡检模式按天分区比对源端与 Doris 的 `COUNT(*)` 及数值列校验和，发现差异后自动执行**单分区重抽 + Doris 临时分区原子替换（`REPLACE PARTITION`）**并联动刷新下游物化视图。
4. **先独立运行，后无缝插件化**：核心契约收口在 `LetheWake.Contracts`（`ISyncEngineService`、`ISourceAdapter`、`IDorisSink`、`IStateStore`），独立运行使用 `LetheWake.Host.Cli` + SQLite 状态库，后续可直接作为 Sidecar/插件接入 `semevia-next`。

## 目录结构

```text
lethewake/
├── configs/lethewake.sample.json   # 示例配置（Oracle MES + MySQL WMS -> Doris 4.0）
├── src/
│   ├── LetheWake.Contracts/        # 强类型配置、DTO 与核心扩展契约
│   ├── LetheWake.Core/             # 流式编码器（Zstd/Gzip）、背压同步引擎、NameGuard 与方言 SqlWriter、分区比对器
│   ├── LetheWake.Host.Cli/         # 独立命令行与常驻调度宿主（支持按 -p:LetheWakeTargets=... 按需裁剪打包）
│   └── Adapters/                   # 按 target 独立可裁剪打包的适配器
│       ├── LetheWake.Sources.Oracle/  # Oracle 适配器（ROWID 分片、UPDATE_TIME / MLOG$_ 增量）
│       ├── LetheWake.Sources.MySql/   # MySQL 适配器（主键分片、UPDATE_TIME 增量）
│       ├── LetheWake.Sink.Doris/      # Doris 4.x Stream Load 写入、临时分区替换、MV 刷新
│       └── LetheWake.Storage.Sqlite/  # 水位断点、表锁、批次历史与巡检记录本地存储
└── tests/
    └── LetheWake.Tests/            # xUnit 单元测试
```

## 快速命令

```powershell
# 构建与测试
dotnet build LetheWake.slnx
dotnet test LetheWake.slnx

# 按 target 裁剪打包（例：只打 MySQL->Doris 包时完全不带 Oracle 驱动 DLL）
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=oracle+doris -o artifacts/oracle-doris
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=mysql+doris  -o artifacts/mysql-doris
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=all          -o artifacts/all

# 检查源库与 Doris 连通性
dotnet run --project src/LetheWake.Host.Cli -- check --config configs/lethewake.sample.json

# 自动探测源表结构、计算 Schema 指纹并生成 Doris 4.x 建表 DDL
dotnet run --project src/LetheWake.Host.Cli -- describe --config configs/lethewake.sample.json --table mes_work_order --ddl

# 单表千万级并发全量初始化
dotnet run --project src/LetheWake.Host.Cli -- sync-full --config configs/lethewake.sample.json --table mes_work_order

# 单次增量同步（含下游 Doris 物化视图增量刷新）
dotnet run --project src/LetheWake.Host.Cli -- sync-inc --config configs/lethewake.sample.json

# 热分区巡检与自动原子自愈
dotnet run --project src/LetheWake.Host.Cli -- inspect --config configs/lethewake.sample.json --heal

# 常驻守护模式（每 60 秒增量同步，每 30 分钟巡检自愈）
dotnet run --project src/LetheWake.Host.Cli -- daemon --config configs/lethewake.sample.json --interval-seconds 60 --inspect-minutes 30
```
