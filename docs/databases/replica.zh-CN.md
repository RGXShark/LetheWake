# 在只读 Oracle 上建立独立副本

[English](replica.md) · [Oracle 配置](oracle.zh-CN.md)

当 MES 备库只有共享的无序号日志，或历史写入回执无法确认时，可以在 CLI 中为单条管道建立独立副本。全程只查询 Oracle，不创建或清理源端日志。原目标、旧 label、未结批次和水位原样保留。旧任务仍须按原流程核查，不要把新副本成功当作旧批次成功。

## 使用条件

- 只支持内置 Oracle → Doris、完整主键（支持可映射的字符串和复合主键）、无变换。先配置连接，确认表结构、数字精度和主键。使用单独的 Doris 测试库、单一写入账号和固定的状态目录。禁用源端日志清理。
- 读方使用命令返回的 `view`。保留 `lw5_` 命名空间给工具独占，禁止外部写入底表或修改视图。所有操作必须由同一状态目录下的单个部署协调，不能从多台独立主机并行发布。需要创建、读取、写入表以及创建和修改视图的权限。
- 每轮用一个 Oracle 查询扫描完整源表，得到[单语句一致读](https://docs.oracle.com/en/database/oracle/oracle-database/21/cncpt/data-concurrency-and-consistency.html)。增量体现在写入 Doris 的变更行。源端读取量、Doris 内部复制量及核对量仍与表规模相关。排序使用核验内存预算及加密临时文件，建议从小表开始。构建中断后重试原操作，只有已确认批次内容完全一致才会跳过。存在未确认写入时改用新的隔离候选。源读取超时或快照过旧时放弃该候选。备库可见内容可能落后于主库。
- 每次都新建独立的非分区 UNIQUE KEY 表，沿用 Doris 的建表副本配置。需要预留多代存储。使用无压缩传输。无日志顺序、无事务级事件历史，轮次之间产生又删除的行不会作为事件保留。
- 单 BE 实验库若默认要求 3 副本，在每次 `rebuild` 或 `refresh` 时明确传入 `--single-replica`。仅该次新表使用单副本，失去冗余保护。生产集群不建议使用。

## 从控制台操作

1. 打开「同步管道」，选择 Oracle → Doris 管道，进入「独立副本」。先查看当前读取视图。若缺少按钮，请确认使用的是允许编辑的本机控制台。
2. 第一次选择「全量重建」。只有在单 BE 实验环境下才展开「建表设置」并勾选单副本。确认后可在「任务」中查看进度。
3. 在「版本记录」中核对总行数、新增或更新、删除和写入批次。点击短版本号可查看物理表名和内容摘要。候选通过核验后仍需显式「发布」，原同步表不受影响。
4. 发布后将读方指向「复制视图名」得到的视图。选择「增量刷新」生成下一代。若目标为零行，先勾选空表确认，再确认切换。没有变化时无需发布。
5. 需要恢复时，在上一个版本旁选择「回滚」。若操作中断，先「刷新状态」核实实际指向。候选、当前代和上一个版本使用与 CLI 相同的收据目录。界面只提供当前可执行的切换，不提供清除历史账本的操作。

## CLI 操作示例

下面使用 PowerShell。将配置路径和管道名换成实际值。发布前检查候选中行数、更新及删除数量，独立核对业务关键字段。程序不会自动切换原表、下游任务或物化视图。

```powershell
$cfg = @('--config','./lethewake.json','--table','CD_UNIT')
lethewake recovery snapshot status @cfg
# 首次仅在 status 返回 active 为 none 时使用
lethewake recovery snapshot rebuild @cfg --expected none --confirm
# A 替换为上一条返回的 receipt.generation
lethewake recovery snapshot publish @cfg --expected none --generation A --confirm
# 复制 A 的快照，在隔离表中合入变更和删除，得到 B
lethewake recovery snapshot refresh @cfg --expected A --confirm
lethewake recovery snapshot publish @cfg --expected A --generation B --confirm
# 需要回滚时，仅允许回到当前代的直接父代
lethewake recovery snapshot rollback @cfg --expected B --generation A --confirm
```

只有明确希望清空读取视图时才在发布命令上附加 `--allow-empty`。需要重新全量时，用 `rebuild --expected 当前代 --confirm`，发布时仍需明确选择新代。

若遇到超时或进程中断，先执行 `status`。如果视图已经指向预期代，请用当前代作为 expected 和 generation 重新验证。没有成功收据的表不能发布。保留状态库旁的 `.replicas` 目录和对应数据库表。工具不自动删除失败的临时表或历史版本。先核查依赖、回滚需要和可用空间。

## 为什么 RPT 还能刷新

Oracle 的物化视图由数据库维护刷新上下文。源端日志缺少序号，仅凭日志存在或 RPT 刷新成功，不能推出外部消费者有可靠的提交游标。由 RPT 库管理员在报表库执行下列只读查询，查看[实际刷新类型和状态](https://docs.oracle.com/en/database/oracle/oracle-database/19/refrn/ALL_MVIEWS.html)。

```sql
SELECT owner, mview_name, refresh_mode, refresh_method,
       last_refresh_type, last_refresh_date, staleness
FROM all_mviews
WHERE owner = :report_owner AND mview_name = :report_view;
```

配置为 FORCE 时应以 LAST_REFRESH_TYPE 判断上次是 FAST 还是 COMPLETE。若查不到记录，还要确认权限、对象名称以及是否走独立调度程序。不要为本工具重建共享日志。
