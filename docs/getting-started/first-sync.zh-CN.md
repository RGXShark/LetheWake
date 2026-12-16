# 将测试表同步到 Doris

[LetheWake](../../README.zh-CN.md) · [English](first-sync.md)

[Oracle](../databases/oracle.zh-CN.md) / [MySQL](../databases/mysql.zh-CN.md) → [Doris](../databases/doris.zh-CN.md) · [连接配置](../configuration/connections.zh-CN.md)

建议先拿一张可以重新生成的测试表试用。下面用示例中的工单表说明。一张表从哪里读、往哪里写、按什么方式同步，这些设置合在一起就是一条“管道”。

| 示例中的名称 | 在哪里使用 |
| --- | --- |
| `MES.WORK_ORDER` | 在 Oracle 中读取的源表 |
| `ods_mes_work_order` | 在 Doris 中接收数据的目标表 |
| `mes_work_order` | 在网页上选择管道，或在命令行填写 `--table` 时使用的名称 |

**已经在用旧版本的用户，请先阅读[升级和回退说明](../../deploy/UPGRADE.md)。** 新版会同时核对管道标识和表的映射。旧配置里的名称相同，并不能说明进度可以直接沿用。

1. **选择项目。** 已在控制台保存连接就继续使用该项目。使用源码示例时，编辑 [lethewake.sample.json](../../configs/lethewake.sample.json) 的副本。`check` 会检查所有源，运行前可从副本移除不用的表和数据源。
2. **确认哪几列能确定一条记录。** 示例中用 `ORDER_ID` 标识工单，用创建时间 `CREATE_TIME` 按天分区，所以 Doris 里完整的键是 `(ORDER_ID, CREATE_TIME)`。请使用创建后不会再变化的分区列，`UPDATE_TIME` 留作读取增量使用。
3. **确定要核对的内容。** 示例用 `QTY` 核对产量，用 `ORDER_ID` 和 `STATUS` 计算校验值。如果你关心的是手工修改过的其他字段，也要把相应的字段加入 `ChecksumColumns`。
4. **查看样本并建表。** 在管道详情里检查列、日期、中文和小数精度，查看生成的建表语句，再到 Doris 中创建目标表。可以参考[工单表及异步物化视图示例](../../configs/doris-4.0-ddl-template.sql)。如果只试同步一张表，先在配置副本中清空 `DownstreamMaterializedViews` 和 `WideTables`，等建好视图再接入。
5. **先执行一次全量同步。** 全量完成后，修改测试库里的一张工单，同时更新它的 `UPDATE_TIME`，再执行增量同步。到 Doris 中检查这张工单，确认修改后的内容已经写入。
6. **试一次只读巡检。** 在测试库里选择最近几天创建的工单，只修改 `STATUS`，保留原来的 `UPDATE_TIME`。如果只读巡检报告了这一天的差异，可以在当天的差异行点击“补数”，确认日期后重建该分区，再做一次巡检，检查这条差异是否已经消失。

**全量同步会按完整的键写入数据，目标表里多出来的行仍可能保留。** 如果源表里已经删除了一条记录，可以通过按日巡检找出差异，再重建对应分区。没有分区列的表会跳过按日巡检，需要另行核对。

## 也可以用命令行操作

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

[管道配置](../configuration/pipelines.zh-CN.md) · [部署与调度](../operations/deployment.zh-CN.md)
