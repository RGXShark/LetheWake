# Read-only Oracle replica

[简体中文](replica.zh-CN.md) · [Oracle setup](oracle.md)

Use a separate CLI replica when the source shares a materialized view log without a sequence, or a previous load has an unknown receipt. The original table, outstanding labels, checkpoint and source logs stay untouched. A successful replica does not resolve an old transaction.

## Requirements

- Built-in Oracle and Doris, a complete primary key (including supported string and composite keys), no transforms. Confirm numeric mappings and disable source log cleanup. Reserve the `lw5_` namespace for the tool in a dedicated database. Use one owner, one persistent state directory and no external writers or DDL on the managed tables or view.
- Each round reads the entire source with a [single consistent Oracle query](https://docs.oracle.com/en/database/oracle/oracle-database/21/cncpt/data-concurrency-and-consistency.html). Refresh copies the previous generation inside Doris, then transfers only changed rows and delete markers over uncompressed Stream Load. A standby can lag the primary. This compares end states and does not preserve intermediate change events.
- The tool builds non-partitioned UNIQUE KEY tables and retains old generations. Budget disk for multiple copies. Sorting uses the verification memory and encrypted spill budgets. For interrupted builds, repeat the same operation. Confirmed batches are skipped only after matching their content. An uncertain write retires that candidate from reuse. Use a small test table first.
- On a single-BE lab cluster with a three-replica default, add `--single-replica` to each `rebuild` or `refresh` call. This removes redundancy for that new table only. Leave it off in production.

## Web console

1. Open **Pipelines**, select an Oracle → Doris pipeline, and open **Replica**. Editing requires a local console with editing enabled.
2. Select **Rebuild** for the first generation. The single-replica option under **Table settings** is intended only for single-BE tests. Track the task in **Tasks**.
3. Check the row, upsert, deletion and batch counts. Expand a short version ID for the physical table and content digest. Select **Publish** and confirm to switch the reader view.
4. Copy the view name for readers. Use **Refresh changes** to build another generation. Empty publication needs a separate acknowledgement. If nothing changed, you can leave the live version in place.
5. Select **Roll back** on the previous version to restore it. After an interruption, reload and verify the active generation first. The console and CLI share the same receipts.

## CLI example

```powershell
$cfg = @('--config','./lethewake.json','--table','CD_UNIT')
lethewake recovery snapshot status @cfg
lethewake recovery snapshot rebuild @cfg --expected none --confirm
# Replace A with receipt.generation. Verify row counts and critical values before publication.
lethewake recovery snapshot publish @cfg --expected none --generation A --confirm
lethewake recovery snapshot refresh @cfg --expected A --confirm
# Replace B with the new receipt.generation and review deletions.
lethewake recovery snapshot publish @cfg --expected A --generation B --confirm
# If needed, return to the immediate parent.
lethewake recovery snapshot rollback @cfg --expected B --generation A --confirm
```

Point readers at the returned `view` only after validation. Existing consumers and materialized views do not switch automatically. To rebuild from scratch later, supply the active ID instead of `none`. Empty publication requires `--allow-empty`. If interrupted, run status before retrying. If publication already took effect, pass that generation as both expected and generation to verify it. Retain the `.replicas` directory next to the state database. Unverified tables cannot be published. Check storage, dependencies and rollback requirements before retiring obsolete objects.

## Oracle reports

A working Oracle report does not establish a reusable CDC cursor. On the reporting database check [ALL_MVIEWS](https://docs.oracle.com/en/database/oracle/oracle-database/19/refrn/ALL_MVIEWS.html), especially LAST_REFRESH_TYPE versus REFRESH_METHOD. A FORCE policy may use a complete refresh. If there is no accessible entry, verify privileges, object identity and the scheduler with the DBA. Do not rebuild shared logs for this workflow.
