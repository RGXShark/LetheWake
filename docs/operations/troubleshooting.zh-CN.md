# 故障排查与恢复

[LetheWake](../../README.zh-CN.md) · [English](troubleshooting.md)

### 常见启动问题

| 看到的情况 | 可以先检查什么 |
| --- | --- |
| 找不到 `dotnet`，或者提示没有匹配的 SDK | 重新打开终端，在项目目录运行 `dotnet --list-sdks`，对照 `global.json` 检查已安装的版本。 |
| 还原 NuGet 包失败 | 查看第一条还原错误，检查包源和网络。还原成功后再编译。 |
| 提示找不到程序或配置文件 | 确认已经使用 `-c Release` 编译，当前目录下有 `configs/local.demo.json`。 |
| 浏览器无法访问，或端口已被占用 | 查看启动窗口中实际显示的地址。若 5080 已占用，把启动命令和浏览器地址中的端口一起改成 5081。 |
| 网页能打开，但没有记录或心跳 | Web 和定时同步程序分别运行。只打开网页不会自动同步表，也不会启动守护进程。 |
| 能看到表名，点开样本或宽表详情却报错 | 列表里的名称来自配置文件。读取源表样本和预览宽表结果需要连接对应数据库。 |

## 配置冲突

`config_disk_changed` 表示配置文件已被外部修改，本次保存被拒绝。保留磁盘上的改动，重启 Web 服务后重新打开项目，核对后再编辑。仅刷新浏览器无法重新载入磁盘文件。

## 同步与恢复

先执行 `lethewake pending --config <配置路径>` 查看未导入的旧进度、当前映射、未结批次和待办。保留原始标签与状态库，按失败阶段排查。

| 现象或错误码 | 下一步 |
| --- | --- |
| `initialization_required` | 核对当前源和目标。新表先初始化，旧表先查[迁移条件](../../deploy/UPGRADE.md)。 |
| `load_pending`、`load_count_unverified` | 按原标签核对状态和行数。要从 Doris 历史补查行数，需事先开启 BE 记录、确认 FE 采集和权限，并设置 `Doris.ReadStreamLoadHistory=true`。历史可能延迟到达。 |
| `mapping_has_unfinished_work` | 恢复原配置核实批次和待办，结清后再变更映射。 |
| `manual_review_required` | 逐条核实下游脚本是否完整应用。仅在确认后执行 `confirm-script`，该操作只登记结果。 |
| `target_busy`、`budget_busy` | 查看同一状态目录内的任务，等待占用者完成。锁文件会保留，不能根据文件存在与否判断进程是否仍在运行。 |
| `source_schema_changed` | 用 `describe` 对照列、精度、标度和目标 DDL。修改 `ExpectedSchemaFingerprint` 无法覆盖已有进度中的结构校验。 |
| `mlog_sequence_gap` | 等待未提交事务完成后复查。永久缺口需先对账，确认可回放范围后重建受影响数据。 |
| 有心跳但任务长期不动 | 查看活动表、阶段和最后进展时间。`HeartbeatIntervalSeconds` 默认 10 秒，心跳过期阈值 300 秒，任务无进展阈值 600 秒。 |
| 日期偏移或增量漏数 | 对照源库业务时间、主机时区、时间列精度和回溯窗口。特别检查 Oracle `DATE` 的时间含义。 |

> 回退 SQLite 只能恢复本地进度。远端已写入的行、已替换的分区和已清理的日志需要单独核对。按[回退步骤](../../deploy/UPGRADE.md)确认可恢复位置后再重启。

[连接配置](../configuration/connections.zh-CN.md)
