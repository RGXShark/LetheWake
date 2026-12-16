<p align="center"><img src="docs/wordmark.svg" width="300" alt="LetheWake"></p>

# LetheWake

**English** · [简体中文](README.zh-CN.md)

[![Release](https://img.shields.io/github/v/release/RGXShark/LetheWake?style=flat-square&color=173942)](https://github.com/RGXShark/LetheWake/releases/latest) [![License](https://img.shields.io/badge/license-Apache--2.0-173942?style=flat-square)](LICENSE) ![.NET 11](https://img.shields.io/badge/.NET-11-173942?style=flat-square) ![Windows and Linux](https://img.shields.io/badge/x64-Windows%20%7C%20Linux-173942?style=flat-square)

**Sync Oracle and MySQL tables to Apache Doris 4.x.** Run full and incremental loads, compare daily partitions, and rebuild just the days that differ. LetheWake is an extensible ETL/ELT engine written in C#.

[Download](https://github.com/RGXShark/LetheWake/releases/latest) · [Quickstart](#quickstart) · [Connect a database](#connections) · [Screenshots](#screenshots) · [Plugin SDK](#plugins) · [Roadmap](#roadmap) · [Docs](#docs)

[![LetheWake Overview showing 47 missing work orders in the December 11 Doris partition](docs/screenshots/en/overview.jpg)](docs/screenshots/en/overview.jpg)

*Overview with sample data. Oracle has 12,840 work orders for December 11. Doris is missing 47 of them.*

<a name="quickstart"></a>

## Try it without a database

Download one archive and extract it completely. Both packages include the .NET runtime. The demo runs locally without a JVM, Docker, an SDK or database credentials.

| Platform | Download | Start the console |
| --- | --- | --- |
| Windows x64 | [LetheWake-win-x64.zip](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-win-x64.zip) | Double-click `Start-LetheWake.cmd`. |
| Linux x64 | [LetheWake-linux-x64.tar.gz](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-linux-x64.tar.gz) | Run `./lethewake.sh` and open the URL it prints. |

Verify your download against [SHA256SUMS.txt](https://github.com/RGXShark/LetheWake/releases/latest/download/SHA256SUMS.txt). Keep the terminal open. On Linux, check the [system requirements](deploy/START.md).

1. Choose **Try the demo**. Preview the five sample orders and confirm the first full sync.
2. Append two orders and run an incremental sync. The local ledger should contain **7 orders**.
3. Run the incremental sync again. The ledger should still contain **7 orders**.

The demo uses local files. Resetting it creates a new copy. Press `Ctrl+C` in the terminal to stop the service.

[Installation](docs/getting-started/installation.md) · [Troubleshooting](docs/operations/troubleshooting.md) · [Build from source](docs/development/build.md) (requires the .NET 11 SDK)

<a name="databases"></a>

## Supported databases

| Database | Role | Built-in support |
| --- | --- | --- |
| [Oracle](src/Adapters/LetheWake.Sources.Oracle/) | Source | Parallel full reads and timestamp-based incremental reads. With a materialized view log, `OracleMlog` also captures inserts, updates, and deletes. Runs without Oracle Instant Client. |
| [MySQL](src/Adapters/LetheWake.Sources.MySql/) | Source | Parallel full reads and timestamp-based incremental reads with a lookback window. Daily checks can catch missed updates and hard deletes. Binlog capture is not yet available. |
| [Apache Doris 4.x](src/Adapters/LetheWake.Sink.Doris/) | Destination | Batch writes with Stream Load, load verification, daily partition checks and replacement, asynchronous materialized view refreshes, and configured SQL scripts. |
| [SQLite](src/Adapters/LetheWake.Storage.Sqlite/) | Local state store | Tracks checkpoints, batches, history, and pending work for each pipeline. Used internally only. |

You can use Oracle and MySQL sources in the same project. The built-in connectors write only to Doris, so direct Oracle-to-MySQL and MySQL-to-Oracle syncs are unavailable. The sample file source and local ledger demonstrate the plugin API.

<a name="connections"></a>

## Connect your databases

Start with a test table. Choose **Create project** and give it a name. To resume an existing project, open it from **Projects**.

### 1. Prepare one source and a destination

| Role | Guide | What you need |
| --- | --- | --- |
| Source | [Oracle](docs/databases/oracle.md) | Service name or SID, owner, table and a read account. |
| Source | [MySQL](docs/databases/mysql.md) | Database, table and a read account for the sync host. |
| Destination | [Doris](docs/databases/doris.md) | FE query port, FE HTTP address, database and a dedicated writer. |

### 2. Save and test connections

**Choose one credential method per connection.** Saving credentials on this computer requires no environment variables. For services running under another account, use environment variables or configure credentials under that account.

In **Manage connections**, select the source and choose **Encrypted on this computer**. Enter the connection details, click **Test connection**, then **Save connection**. Repeat for Doris. Testing a draft does not save it.

If the sample shows `missing_secret_env`, open the affected connection and supply credentials. The overview checks every configured connection, including unused samples.

[Connection setup](docs/configuration/connections.md) · [Credentials and rotation](docs/CONNECTIONS.md)

<a name="sync-table"></a>

### 3. Run the first sync

1. In **Pipelines**, select the source and destination tables. Check the primary key, partition column, update timestamp and sample rows.
2. Review the proposed Doris schema. Create the target table if it is missing, or ask your DBA to create it.
3. Run a full sync. Update a test row and its `UPDATE_TIME`, run an incremental sync and verify the new value in Doris.
4. Run **Check only**. Review any differences before choosing a partition to rebuild.

**A full sync can leave extra rows in Doris.** Use daily checks to detect hard deletes on partitioned tables. Tables without a partition column need separate verification.

[First sync walkthrough](docs/getting-started/first-sync.md) · [Pipeline settings](docs/configuration/pipelines.md) · [CLI and Web API](docs/reference/commands.md)

<a name="deployment"></a>

### 4. Schedule recurring runs

Set the sync and inspection intervals on the initialized pipeline. Starting the schedule triggers an immediate incremental run. Check automatic repair settings first. Stop the schedule before switching projects. Closing a browser tab leaves the service running.

[Deployment and scheduling](docs/operations/deployment.md) · [Upgrade and rollback](deploy/UPGRADE.md)

<a name="screenshots"></a>

## Inside the console

| Oracle connection | Pipelines |
| :---: | :---: |
| [![Oracle connection](docs/screenshots/en/connections.jpg)](docs/screenshots/en/connections.jpg) | [![Pipelines](docs/screenshots/en/pipelines.jpg)](docs/screenshots/en/pipelines.jpg) |

| Partition checks | Wide tables |
| :---: | :---: |
| [![Partition checks](docs/screenshots/en/inspections.jpg)](docs/screenshots/en/inspections.jpg) | [![Wide tables](docs/screenshots/en/wide-table.jpg)](docs/screenshots/en/wide-table.jpg) |

[Console tour](docs/getting-started/console.md)

## When to use LetheWake

Suppose a factory tracks work orders in a manufacturing execution system (MES) and receipts in a warehouse management system (WMS). To see how many finished units actually reached the warehouse, sync both tables to Doris and join them there for reporting.

Now suppose someone marks a work order as complete without changing `UPDATE_TIME`. A timestamp-based sync can miss the edit, and the row counts still match. Include the status column in the checksum to catch that change during a daily partition check. Once you know which day differs, you can rebuild just that partition.

LetheWake can rename columns, convert types, map values and filter rows. Doris handles joins and aggregations. For workloads requiring MySQL binlog capture or a built-in destination other than Doris, check the [roadmap](#roadmap) before adopting it.

[Architecture and code map](docs/development/architecture.md) · [Benchmarks](docs/reference/benchmarks.md)

<a name="plugins"></a>

## Extend LetheWake

You can add a source, normalize status codes from different systems, or write to a new destination. Each of these steps has its own plugin interface. Oracle, MySQL, and Doris connectors ship with the host. **Existing configurations still work, and the first startup needs no plugin directory.**

Download the [Plugin SDK](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-plugin-sdk.zip) and install the .NET 11 SDK to build a source, transform or sink outside this repository. The built-in hosts can load your plugin without recompilation. Enable only trusted packages.

[Plugin quickstart](docs/development/plugins.md) · [Build from source](docs/development/build.md)

<a name="roadmap"></a>

## Roadmap

The goal is to keep the same checkpoint, reconciliation, and recovery workflows when switching operational databases or analytics platforms. Each connector will document which operations it supports and which failures it can recover from automatically.

**These are candidates for future work. They are not available today, and the release order and dates are undecided.**

| Area | Work under consideration |
| --- | --- |
| More sources | Evaluate PostgreSQL and SQL Server for full reads, incremental reads, and reconciliation. |
| More destinations | Evaluate analytical databases such as ClickHouse. Test batch writes, retries, updates, deletes, and recovery for each destination. |
| More transformations | Explore splitting complex fields, applying data quality rules, and reusing transformation settings across pipelines. |
| More ways to capture changes | Evaluate MySQL binlog and other change logs to track edits and deletes when a table lacks a reliable update timestamp. |

A database joins the support matrix only after its read, write, recovery, and reconciliation capabilities have been checked individually.

<a name="docs"></a>

## Documentation

| Task | Guides |
| --- | --- |
| Getting started | [Installation](docs/getting-started/installation.md) · [Console tour](docs/getting-started/console.md) · [First sync walkthrough](docs/getting-started/first-sync.md) |
| Database setup | [Oracle](docs/databases/oracle.md) · [MySQL](docs/databases/mysql.md) · [Doris](docs/databases/doris.md) |
| Configuration | [Connection setup](docs/configuration/connections.md) · [Credentials and rotation](docs/CONNECTIONS.md) · [Pipeline settings](docs/configuration/pipelines.md) |
| Operations | [Deployment and scheduling](docs/operations/deployment.md) · [Troubleshooting](docs/operations/troubleshooting.md) · [CLI and Web API](docs/reference/commands.md) |
| Development | [Build from source](docs/development/build.md) · [Architecture and code map](docs/development/architecture.md) · [Plugin quickstart](docs/development/plugins.md) · [Benchmarks](docs/reference/benchmarks.md) |

<a name="oracle-mlog"></a>

For Oracle change logs and hard deletes, see [OracleMlog](docs/databases/oracle.md#oracle-mlog).

## License

LetheWake is licensed under the [Apache License 2.0](LICENSE) (`Apache-2.0`). Third-party dependencies and independently distributed plugins are subject to their own licenses.
