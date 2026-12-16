# 管道配置和首次同步起点

[LetheWake](../../README.zh-CN.md) · [English](pipelines.md)

每条连接只选一种凭据来源。选择「本机加密保存」后，无需再设置系统环境变量。服务使用其他账户运行时，可用环境变量，或在服务账户下重新绑定。

下表的环境变量名来自示例配置。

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

[首次同步教程](../getting-started/first-sync.zh-CN.md)
