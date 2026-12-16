# Pipeline settings and the first checkpoint

[LetheWake](../../README.md) · [简体中文](pipelines.zh-CN.md)

Choose **one** credential method per connection. Saving credentials on this computer requires no environment variables. For services running under another account, use environment variables or configure credentials under that account.

The environment variable names below belong to the sample configuration.

| Setting | What to configure |
| --- | --- |
| `Sources` | Supply the Oracle connection string in `MES_ORACLE_CONN` and the MySQL connection string in `WMS_MYSQL_CONN`. The `check` command checks all configured sources. |
| `Doris` | Set the FE HTTP endpoint, query host and port, database name, and a dedicated user account. Supply the password in `DORIS_PASSWORD`. For direct BE connections, also set `BeHttpEndpoints` and keep the FE endpoint for verification. |
| `ProjectName`, `PipelineId` | Keep both stable once assigned. Preserve the original ID when changing the display name. If multiple addresses point to one instance, explicitly set the source `InstanceId` and destination `ClusterId`. |
| `Limits` | Set concurrency limits for pipelines, reads per source, and writes across processes sharing a state directory. The buffer budget is an estimate based on batch size. Actual memory use also includes driver, compression, and runtime overhead. |
| `PrimaryKeys`, `PartitionColumn` | Choose a key you can verify is unique. For daily partitions, use an immutable creation timestamp and include it in the projected columns. The full destination key in the example is `(ORDER_ID, CREATE_TIME)`. |
| `Columns`, `UpdateTimeColumn` | Leave the column list empty to discover all columns. An explicit projection must include the full key. For timestamp-based incremental syncs, also include the update timestamp column. |
| `ChecksumColumns`, `ChecksumNumericColumn` | Choose columns that capture changes to business data. Rebuilding a nonempty partition requires at least one checksum. Row counts alone cannot detect changed values when the count stays the same. |
| `DownstreamMaterializedViews`, `WideTables` | If you start by testing only the base tables, remove references to any undeployed downstream views and their corresponding wide table configurations. Create and verify the views in Doris before enabling downstream updates. |

The source account needs read access to the tables and their metadata. Oracle can split reads by physical block using `ROWID`. If the account lacks the required data dictionary privileges, LetheWake tries time ranges, then numeric primary key ranges, then a full table scan. Grant the Doris account the privileges it needs for loads, queries, partition operations, and views.

`Initialization` applies only when there is no compatible saved progress. Even a successful full sync of an empty table records a starting point.

| Strategy | When to use it |
| --- | --- |
| `RequireFull` | The default. Run `sync-full` before starting incremental syncs. |
| `FromTime` | If historical data is already in place, set `InitialTime` to a timestamp with a time zone offset. |
| `FromNow` | Accept changes only from the first recorded source database time onward. Restarts reuse the saved starting point. |
| `FromSequence` | For Oracle log-based incremental syncs, set `InitialSequence` to the last sequence number already processed. Reads start after that number. |

[First sync walkthrough](../getting-started/first-sync.md)
