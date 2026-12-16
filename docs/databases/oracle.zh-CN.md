# 准备 Oracle 源库

[LetheWake](../../README.zh-CN.md) · [English](oracle.md)

请 DBA 确认数据库服务名、监听地址、端口、schema 和表名，并允许 Web 或同步服务所在主机连接。下例假设专用账户 `MES_RO` 已存在，由具备相应授权的 DBA 在正确的 PDB 中执行。按真实对象替换名称。

```sql
GRANT CREATE SESSION TO MES_RO;
GRANT SELECT ON MES.WORK_ORDER TO MES_RO;
```

- **普通全量和时间增量**。默认 `UpdateTime` 无需创建物化视图日志。确认 `MES.WORK_ORDER` 有稳定主键 `ORDER_ID`、不可变分区时间 `CREATE_TIME` 和每次修改都会更新的 `UPDATE_TIME`。示例还读取 `PRODUCT_ID`、`LINE_ID`、`QTY`、`STATUS`。列名按实际大小写填写。用同步账户验证表结构、主键元数据和样本可读。按实际负载评估更新时间列索引。
- **可选的 OracleMlog**。需要捕获物理删除时，先由 DBA 检查现有物化视图日志及其使用者。按后文的 [Oracle 日志设置](#oracle-mlog) 核对主键、序列和额外分区列，在管道指定真实日志表名。跨 schema 时还需授予同步账户对该日志表的读取权限。保持自动清理关闭，不要给普通时间增量账户授予删除权限。详见 [Oracle 日志文档](https://docs.oracle.com/en/database/oracle/oracle-database/19/sqlrf/CREATE-MATERIALIZED-VIEW-LOG.html)。

<a name="oracle-mlog"></a>

## 变更日志与删除处理

`UpdateTime` 适合每次变更都可靠更新同一时间列的表。回溯窗口之外的迟交事务、未更新时间的人工改数和物理删除可能漏过，需通过历史巡检或日志补足。

`OracleMlog` 按序号有界读取日志，按完整目标键处理更新和删除。假设源主键为 `ORDER_ID`，`CREATE_TIME` 是主键之外的不可变分区列，可由 DBA 核对后创建以下日志。

```sql
CREATE MATERIALIZED VIEW LOG ON MES.WORK_ORDER
WITH PRIMARY KEY, SEQUENCE (CREATE_TIME) INCLUDING NEW VALUES;
```

设置 `OracleMlogTable` 并核实已消费序号。长事务、回滚和跨表取号可能产生序号缺口，遇到缺口会暂停推进和清理。只有确认日志独占且可以回放后，才考虑同时开启 `DedicatedOracleMlog` 和 `PurgeOracleMlogAfterSync`。详见[日志试点与回退条件](../../deploy/UPGRADE.md)。

[Doris](doris.zh-CN.md) · [连接配置](../configuration/connections.zh-CN.md) · [首次同步教程](../getting-started/first-sync.zh-CN.md)
