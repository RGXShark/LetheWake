# Troubleshooting and recovery

[LetheWake](../../README.md) · [简体中文](troubleshooting.zh-CN.md)

### Troubleshooting startup

| Symptom | What to check |
| --- | --- |
| `dotnet` is missing or no compatible SDK is found | Reopen the terminal, run `dotnet --list-sdks` from the repository root, and compare the installed versions with `global.json`. |
| NuGet restore fails | Start with the first restore error. Check the package sources and network connection, then restore before rebuilding. |
| The executable or configuration file cannot be found | Verify that you built with `-c Release` and that `configs/local.demo.json` exists under the current directory. |
| The browser cannot connect or the port is in use | Check the address printed by the Web host. If port 5080 is busy, change it to 5081 in both the startup command and the browser URL. |
| The console opens but shows no runs or heartbeat | The Web host and the sync daemon run separately. Opening the console does not start the daemon or sync any tables. |
| Pipeline names appear but previews fail | Names come from the configuration file. Source samples and wide table previews require access to the corresponding database. |

## Configuration conflicts

`config_disk_changed` means the file changed outside the running Web service. The save was refused. Keep the external changes, restart the Web service, reopen the project and reapply the intended edit. Refreshing the browser alone does not reload the file.

## Sync and recovery

First, run `lethewake pending --config <config-path>` to review any unimported legacy progress, the current mapping, unfinished batches, and pending work. Preserve the original labels and state database while you investigate the stage that failed.

| Symptom or error code | Next step |
| --- | --- |
| `initialization_required` | Verify the current source and destination. Initialize new tables first. For existing tables, review the [migration requirements](../../deploy/UPGRADE.md) first. |
| `load_pending`, `load_count_unverified` | Check the status and row count using the original label. To retrieve row counts from Doris history, enable BE recording in advance, confirm FE collection and permissions, and set `Doris.ReadStreamLoadHistory=true`. History records may take time to appear. |
| `mapping_has_unfinished_work` | Restore the original configuration, review the batches and pending work, and finish them before changing the mapping. |
| `manual_review_required` | Check each downstream script to verify that it ran in full. Run `confirm-script` only after verification. The command only records the result. |
| `target_busy`, `budget_busy` | Check for tasks sharing the state directory and wait for the current holder to finish. Lock files persist, so their presence alone cannot tell you whether a process is still running. |
| `source_schema_changed` | Use `describe` to compare columns, precision, scale, and destination DDL. Changing `ExpectedSchemaFingerprint` cannot override schema checks against saved progress. |
| `mlog_sequence_gap` | Wait for open transactions to finish, then check again. For a permanent gap, reconcile the data first, verify the range you can replay, and rebuild the affected data. |
| Heartbeat is active but the task has stalled | Check the active table, current stage, and time of last progress. The defaults are 10 seconds for `HeartbeatIntervalSeconds`, 300 seconds for a stale heartbeat, and 600 seconds for a task with no progress. |
| Dates are shifted or incremental syncs miss rows | Compare the source database's business time, host time zone, timestamp precision, and lookback window. Pay particular attention to how the source interprets Oracle `DATE` values. |

> Rolling back SQLite restores only local progress. Separately verify any rows already written to the destination, partitions already replaced, and logs already purged. Follow the [rollback steps](../../deploy/UPGRADE.md) to confirm the recovery point before restarting.

[Connection setup](../configuration/connections.md)
