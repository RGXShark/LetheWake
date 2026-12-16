# Prepare a MySQL source

[LetheWake](../../README.md) · [简体中文](mysql.zh-CN.md)

Ask the DBA to confirm the port and database and provision a dedicated account for the actual sync host. This example assumes the account already exists. Replace `sync-host.example.com` with the host part of that MySQL account.

```sql
GRANT SELECT ON `wms`.`inventory_log` TO 'wms_ro'@'sync-host.example.com';
```

- Check that the account can read `wms.inventory_log` and see the column and primary key metadata. The sample uses `id`, `create_time`, `update_time`, `warehouse_id`, `sku_code` and `delta_qty`. Keep the primary key `id` and partition timestamp `create_time` stable. Have the application update `update_time` on every edit.
- Timestamp-based MySQL sync requires neither binlog nor replication privileges. The sample uses a 120-second lookback. Adjust `LookbackSeconds` for transaction delays and verify time zones and timestamp precision. Use daily checks to detect hard deletes and missed edits. See [MySQL GRANT](https://dev.mysql.com/doc/refman/8.4/en/grant.html).

For either source, run a full sync on a test table. Change one row and its update timestamp, run an incremental sync, and check that row in Doris. Finish with a read-only partition check. For custom tables, review the table names, columns, checksums, destination and downstream views in [Sync your own table](../getting-started/first-sync.md).

[Doris](doris.md) · [Connection setup](../configuration/connections.md) · [First sync walkthrough](../getting-started/first-sync.md)
