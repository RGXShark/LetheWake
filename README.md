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

## Preflight, mappings, recovery review and diagnostics (W3)

The W3 console adds four read-first operator workflows. All are local/offline operations; preflight and previews are read-only and do not authorize a later risky action.

- **Preflight.** Before running a pipeline, open its action menu and choose Preflight, or run `lethewake preflight --config <path> --table <name> --op full --json`. The report groups blockers, warnings, ready and unknown checks with machine codes, affected columns, next steps and a trace ID (CLI exit `0` ready, `1` blocked, `2` invalid, `130` cancelled). It starts no source read, target PUT, DDL, acknowledgement, refresh or watermark write. A later run rechecks permissions, schema and configuration. Creating a missing target is a separate time-limited confirmation.
- **Column mapping.** The Mapping tab shows every source column with native type, precision/scale, allowed target types, risk and the reason for any block. Unconfirmed or lossy decisions never reach DDL. Saving stores explicit overrides in the pipeline (`MappingOverrides`, CLI `lethewake mapping inspect|preview|apply --config <path> --table <name> [--override <COL=TYPE[:REASON]>] [--reset <COL>] [--confirm] [--json]`); the same confirmed decisions drive DDL, full/incremental encoding and comparison after a restart. Free-form SQL is not accepted.
- **Recovery review.** The Recovery tab classifies open batches as verified, pending, unknown, conflict or failed (Verified batches are never counted as pending), pages through the complete list, and opens details only by full label. Recheck appends read-only evidence; preview never executes. A local safe action such as acknowledging a Verified batch needs a single-use, time-limited server approval token, revalidation under the original lock, and is recorded in the SQLite audit trail (`lethewake recovery list|detail|recheck|preview|audit --config <path> ...`). Unknown batches are never resent, advanced, refreshed or replaced.
- **Run diagnostics.** Task details link to a run-level summary: stage latency percentiles (P50/P95/P99 with sample count and time range), throughput, bytes, batches, retries and the pinned first error. Uncollected stages are shown as not collected rather than zero. The drawer previews a redacted, bounded, versioned report before export (`lethewake diagnostics summary|export --config <path> [--preview] [--out <path>]`). Credentials, Authorization headers, URL tokens, connection strings, raw SQL/responses, business rows and local absolute paths are removed; diagnostic failures never change sync results or mask the first error.

  By default the CLI retains no diagnostics file and a separate `diagnostics` process can only see its own process memory. To read a completed sync or inspection from another CLI process, explicitly retain a report and then read that file with `--input` (Chinese and space-containing paths are supported):

  ```powershell
  # 1) Write once after the run summary; without --diagnostics-out no report file is created.
  lethewake sync-full --config <path> --table orders --diagnostics-out "reports/订单 诊断.json"
  lethewake sync-inc  --config <path> --diagnostics-out "reports/增量 诊断.json"
  lethewake inspect   --config <path> --table orders --diagnostics-out "reports/巡检 诊断.json"

  # 2) Read it from a different CLI process; the project name must match exactly (Ordinal).
  lethewake diagnostics summary --config <path> --input "reports/订单 诊断.json" --table orders --limit 20 --json

  # 3) Preview prints redacted JSON to stdout only and never writes a file.
  lethewake diagnostics export --config <path> --input "reports/订单 诊断.json" --preview --json

  # 4) Export as a new report atomically; an existing target is never overwritten.
  lethewake diagnostics export --config <path> --input "reports/订单 诊断.json" --out "reports/导出 诊断.json" --json
  ```

  `--diagnostics-out <path>` is optional on `sync-full`, `sync-inc` and `inspect`. It runs after the run summary for both success (exit `0`) and controlled failure (exit `1`), and persists only bytes returned by a successful redacted export. A same-directory temp file (`<fileName>.<guid>.tmp`) is flushed and moved with no-overwrite semantics: an existing target (`diagnostics_file_exists`), unwritable path (`diagnostics_write_failed`) or export failure (`diagnostics_export_failed`) only prints a stderr warning and a file-log entry, and never changes the primary exit code (`130` cancellation stays `130`). `--diagnostics-out` requires a non-empty path value not starting with `--` (exit `2` otherwise).

  `--input <path>` is untrusted input: before use the CLI checks that it is a readable regular file within `--max-bytes` and at most 8 MiB, that the root is a valid JSON object with `schemaVersion` 1, that `projectName` is non-empty and exactly equal to the configured project (otherwise `diagnostics_project_mismatch`, preventing cross-project reads), and that `runs` is an array of objects. The whole tree is then passed through the redaction boundary again before case-insensitive `--table` filtering and bounded `--max-runs`, `--max-events`, `--max-bytes` and `--timeout-ms` trimming with recalculated counts. Invalid, missing, unreadable, oversized or cross-project input exits `2` with a localized machine-code error on stderr; a timeout exits `1`. `--preview` prints only to stdout and writes nothing; `--out` uses the same atomic no-overwrite writer and returns `1` on an existing or unwritable target without touching the existing file. Without `--input`, JSON adds `source: "process_memory"` and a localized `hint`, and text output states that only this process memory is being read and shows the `--diagnostics-out <path>` / `--input <path>` workflow instead of presenting an empty result as historical sync data.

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

## Check what reached Doris

Open a pipeline’s comparison tab to check missing rows, extra rows and changed fields. A successful load alone cannot prove that both tables match. See the [verification guide](docs/databases/verification.md) for readback, scheduling and limits.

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

For a read-only standby, shared log without a sequence, or an unresolved old batch, open **Pipelines → Replica** or use the CLI to [build and publish an isolated replica](docs/databases/replica.md). A refresh scans the full source, transfers changed rows and delete markers, and requires explicit confirmation to publish a separate reader view.

## License

LetheWake is licensed under the [Apache License 2.0](LICENSE) (`Apache-2.0`). Third-party dependencies and independently distributed plugins are subject to their own licenses.
