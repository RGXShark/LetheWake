# Sync a test table to Doris

[LetheWake](../../README.md) · [简体中文](first-sync.zh-CN.md)

[Oracle](../databases/oracle.md) / [MySQL](../databases/mysql.md) → [Doris](../databases/doris.md) · [Connection setup](../configuration/connections.md)

Start with a test table you can recreate. We'll use the work order table from the sample configuration. A **pipeline** defines where to read a table, where to write it, and how to sync it.

| Name in the sample | Where to use it |
| --- | --- |
| `MES.WORK_ORDER` | Source table in Oracle |
| `ods_mes_work_order` | Destination table in Doris |
| `mes_work_order` | Pipeline name to select in the Web console or pass to `--table` on the command line |

**If you're upgrading from an earlier version, read the [upgrade and rollback guide](../../deploy/UPGRADE.md) first.** LetheWake now checks both the pipeline ID and the table mapping. A matching name in an older configuration is no guarantee that you can reuse the saved sync position.

1. **Choose a project.** If you saved connections in the console, keep using that project. For the source sample, edit a copy of [lethewake.sample.json](../../configs/lethewake.sample.json). Remove unused sources and their tables before running `check`, which probes every configured source.
2. **Choose the key columns.** In this example, `ORDER_ID` identifies a work order and `CREATE_TIME` determines its daily partition. The full key in Doris is `(ORDER_ID, CREATE_TIME)`. Choose a partition column whose value never changes after the row is created. Reserve `UPDATE_TIME` for incremental reads.
3. **Decide what to compare.** The sample compares total production quantities using `QTY` and computes a checksum from `ORDER_ID` and `STATUS`. To detect manual edits to other fields, add those fields to `ChecksumColumns`.
4. **Preview the data and create the table.** Open **Pipeline details** and check the columns, dates, Chinese characters, and decimal precision in the sample. Review the generated DDL, then create the destination table in Doris. See the [example work order table and asynchronous materialized view](../../configs/doris-4.0-ddl-template.sql). To try syncing just one table, clear `DownstreamMaterializedViews` and `WideTables` in your copy of the configuration. Add them back after you create the view.
5. **Run a full sync first.** Once it finishes, edit a work order in the test database and update its `UPDATE_TIME` at the same time. Run an incremental sync, then look up the work order in Doris to verify that the changes arrived.
6. **Try a read-only partition check.** In the test database, choose a work order created in the last few days. Change only `STATUS` and leave `UPDATE_TIME` untouched. Select **Check only** in the Web console. If the report shows a mismatch for that day, select **Rebuild** on that day's row and confirm the date. Run the check again to verify that the mismatch is gone.

**A full sync writes rows using the full key. Extra rows in the destination table can remain.** If someone deletes a source row, use a daily partition check to find the mismatch, then rebuild the affected partition. LetheWake skips daily checks for tables without a partition column. You'll need to verify those tables separately.

## Run the same steps from the command line

These Bash examples assume that the published `lethewake` executable is on your `PATH` and that you've set the connection environment variables. To run from source, replace the leading `lethewake` in each command with `dotnet run --project src/LetheWake.Host.Cli -c Release --no-build --` and use an absolute path to the configuration file.

```bash
CFG=/etc/lethewake/lethewake.json
TABLE=mes_work_order

lethewake check --config "$CFG"
lethewake describe --config "$CFG" --table "$TABLE" --ddl
lethewake preview --config "$CFG" --table "$TABLE" --limit 20
```

`describe --ddl` only prints the table creation statement. Make sure you've created the destination table before running any of the following commands. Run each one as needed.

```bash
lethewake sync-full --config "$CFG" --table "$TABLE"
lethewake sync-inc --config "$CFG" --table "$TABLE"
lethewake inspect --config "$CFG" --table "$TABLE" --no-heal
lethewake pending --config "$CFG" --table "$TABLE"
```

`inspect --no-heal` only checks for differences. The command can succeed even if some partitions differ or were skipped. Check the report for the dates and reasons. Use `pending` to see older sync positions awaiting import, batches whose writes still need verification, and unfinished follow-up tasks.

[Pipeline settings](../configuration/pipelines.md) · [Deployment and scheduling](../operations/deployment.md)
