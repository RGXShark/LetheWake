# 准备 MySQL 源库

[LetheWake](../../README.zh-CN.md) · [English](mysql.md)

请 DBA 确认端口和库名，为实际同步主机准备专用账户。下例假设账户已存在，`sync-host.example.com` 代表 MySQL 中登记的客户端主机部分。请使用实际的账户和主机组合。

```sql
GRANT SELECT ON `wms`.`inventory_log` TO 'wms_ro'@'sync-host.example.com';
```

- 以同步账户确认 `wms.inventory_log` 可读、列与主键元数据可见。示例列为 `id`、`create_time`、`update_time`、`warehouse_id`、`sku_code`、`delta_qty`。`id` 为主键，`create_time` 保持不变，业务写入方负责每次更新 `update_time`。
- 当前 MySQL 使用时间增量，无需开启 binlog 或授予复制权限。示例回溯 120 秒。根据事务延迟调整 `LookbackSeconds`，统一时区并检查时间精度。物理删除或未更新时间的修改依靠按日巡检发现。参见 [MySQL 授权文档](https://dev.mysql.com/doc/refman/8.4/en/grant.html)。

两种源都建议先用测试表做全量，再修改一行并更新时间，执行一次增量，在 Doris 对照该行。最后运行只读巡检，确认没有遗漏。若使用自己的表，先修改表名、列映射、校验列、目标表及下游配置，详见[同步自己的表](../getting-started/first-sync.zh-CN.md)。

[Doris](doris.zh-CN.md) · [连接配置](../configuration/connections.zh-CN.md) · [首次同步教程](../getting-started/first-sync.zh-CN.md)
