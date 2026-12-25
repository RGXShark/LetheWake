# Prepare an Oracle source

[LetheWake](../../README.md) · [简体中文](oracle.zh-CN.md)

## Reading a standby or sharing a materialized view log

Run preflight using the actual sync account. Check the database role, open mode and apply lag separately. A physical standby's clock and apply lag do not prove which business timestamps are safely visible. The built-in Oracle connector therefore blocks automatic timestamp advancement on a physical standby, including a full sync that would initialize that checkpoint. A longer lookback alone cannot establish a safe boundary. Retain the previous checkpoint and reconcile after a role change.

If the existing log has `SEQUENCE = NO`, keep it intact. Do not enable cleanup or use another report's refresh position. Check a stable unique key first. A timestamp candidate needs confirmed precision, coverage of every modification and a verified visibility boundary. Physical deletes require separate reconciliation. For a snapshot comparison, use an isolated empty target and check deleted keys as well as counts. Repeated upserts into a populated table can leave deleted rows behind.

Resolve outstanding batches before changing strategies. Record the old checkpoint, plan the backfill and validate the new target before switching readers. The [isolated swap experiment](../../tests/Integration/README.md#w4) does not enable automatic replacement.

Ask your DBA for the service name, listener address and port, schema and table names. Confirm connectivity from the host running LetheWake. The following grants assume an existing dedicated account `MES_RO`. Have an authorized DBA substitute the actual names and run them in the correct PDB.

```sql
GRANT CREATE SESSION TO MES_RO;
GRANT SELECT ON MES.WORK_ORDER TO MES_RO;
```

- **Full and timestamp-based syncs**. The default `UpdateTime` strategy needs no materialized view log. Verify that `MES.WORK_ORDER` has a stable key `ORDER_ID`, an immutable partition timestamp `CREATE_TIME` and an `UPDATE_TIME` that changes on every edit. The example also reads `PRODUCT_ID`, `LINE_ID`, `QTY` and `STATUS`. Match the actual identifier case. Verify that the sync account can see the columns, primary key metadata and sample rows. Evaluate an index on the update timestamp for your workload.
- **Optional OracleMlog**. For hard deletes, have the DBA check existing materialized view logs and their consumers first. Follow [Oracle log setup](#oracle-mlog) to verify the primary key, sequence and additional partition column, and configure the actual log table name. Grant read access to the log table for cross-schema reads. Leave automatic cleanup off. Timestamp-based sync accounts need no delete privilege. See [Oracle's log documentation](https://docs.oracle.com/en/database/oracle/oracle-database/19/sqlrf/CREATE-MATERIALIZED-VIEW-LOG.html).

<a name="oracle-mlog"></a>

## Change logs and deletes

Use `UpdateTime` for tables where every change reliably updates the same timestamp column. This method can miss transactions that commit after the lookback window, manual edits that leave the timestamp unchanged, and physical deletes. Use historical partition checks or change logs to catch them.

`OracleMlog` reads bounded ranges of log entries by sequence number and uses the full destination key for updates and deletes. In this example, `ORDER_ID` is the source primary key and `CREATE_TIME` is an immutable partition column outside that key. After verifying these assumptions, the DBA can create the log with the following statement.

```sql
CREATE MATERIALIZED VIEW LOG ON MES.WORK_ORDER
WITH PRIMARY KEY, SEQUENCE (CREATE_TIME) INCLUDING NEW VALUES;
```

Set `OracleMlogTable` and verify the last sequence number processed. Long-running transactions, rollbacks, and sequence allocation across tables can leave gaps. When LetheWake encounters a gap, it stops advancing the checkpoint and pauses log cleanup. Only consider enabling both `DedicatedOracleMlog` and `PurgeOracleMlogAfterSync` once you have confirmed that LetheWake has exclusive use of the log and that you can replay it. See [Oracle log pilot and rollback criteria](../../deploy/UPGRADE.md).

[Doris](doris.md) · [Connection setup](../configuration/connections.md) · [First sync walkthrough](../getting-started/first-sync.md)
