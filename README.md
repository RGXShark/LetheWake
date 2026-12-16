# LetheWake · A lightweight, extensible ETL/ELT engine for .NET

**English** · [简体中文](README.zh-CN.md)

LetheWake **syncs tables from Oracle and MySQL to Apache Doris 4.x, checks for discrepancies, and rebuilds the partitions that need repair**. Run a full or incremental sync from the command line, schedule recurring jobs with the daemon, or use the Web console to inspect individual runs. LetheWake is written in C# and runs on .NET 11 without a JVM.

You can rename columns, convert types, map values, and filter rows before writing. Doris handles joins and aggregations. To support another data source, transformation, or destination, build a plugin without recompiling the CLI or Web host.

[Quickstart](#quickstart) · [Database setup](#connections) · [Supported databases](#databases) · [Plugin development](#plugins) · [Screenshots](#screenshots) · [Deployment](#deployment) · [Roadmap](#roadmap)

[![LetheWake Overview showing 47 missing work orders in the December 11 Doris partition](docs/screenshots/en/overview.jpg)](docs/screenshots/en/overview.jpg)

*Overview with sample data. Oracle has 12,840 work orders for December 11. Doris is missing 47 of them.*

Suppose a factory tracks work orders in a manufacturing execution system (MES) and receipts in a warehouse management system (WMS). To see how many finished units actually reached the warehouse, sync both tables to Doris and join them there for reporting.

Now suppose someone marks a work order as complete without changing `UPDATE_TIME`. A timestamp-based sync can miss the edit, and the row counts still match. Include the status column in the checksum to catch that change during a daily partition check. Once you know which day differs, you can rebuild just that partition.

<a name="databases"></a>

## Supported databases

| Database | Role | Built-in support |
| --- | --- | --- |
| [Oracle](src/Adapters/LetheWake.Sources.Oracle/) | Source | Parallel full reads and timestamp-based incremental reads. With a materialized view log, `OracleMlog` also captures inserts, updates, and deletes. Runs without Oracle Instant Client. |
| [MySQL](src/Adapters/LetheWake.Sources.MySql/) | Source | Parallel full reads and timestamp-based incremental reads with a lookback window. Daily checks can catch missed updates and hard deletes. Binlog capture is not yet available. |
| [Apache Doris 4.x](src/Adapters/LetheWake.Sink.Doris/) | Destination | Batch writes with Stream Load, load verification, daily partition checks and replacement, asynchronous materialized view refreshes, and configured SQL scripts. |
| [SQLite](src/Adapters/LetheWake.Storage.Sqlite/) | Local state store | Tracks checkpoints, batches, history, and pending work for each pipeline. Used internally only. |

You can use Oracle and MySQL sources in the same project. The built-in connectors write only to Doris, so direct Oracle-to-MySQL and MySQL-to-Oracle syncs are unavailable. The sample file source and local ledger demonstrate the plugin API.

<a name="quickstart"></a>

## Quickstart

### Run the portable build

Download the Windows x64 ZIP or Linux x64 tarball from [GitHub Releases](https://github.com/RGXShark/LetheWake/releases/latest). Check its SHA-256 against `SHA256SUMS.txt` and extract the complete archive. The portable build includes .NET. The source ZIP from GitHub needs the SDK.

- **Windows** — Double-click `Start-LetheWake.cmd`. The launcher opens the browser after the local server is ready. Keep the window open.
- **Linux** — Run `./lethewake.sh` from the extracted folder and open the loopback URL printed in the terminal. Use a host with ICU, time zone data and standard system libraries.
- **Try the demo** — Preview five orders. Run and confirm the initial full sync. Append two orders, then run two incremental syncs. The ledger should show 5, 7 and 7 orders. Reset creates a fresh demo directory and leaves the previous one intact.
- **Create project** — Give the project a name, configure both connections, and choose a source and destination table. Use **List tables** to retrieve up to 500 names, or type a name. Check the schema, key, partition column and sample. For a new Doris table, review the generated SQL in **Schema** and explicitly confirm **Create missing table**. Existing tables are left in place. For custom distribution or replica settings, have the DBA apply the reviewed DDL separately.
- **Schedule** — After initialization, open the pipeline and choose the sync and inspection intervals. Starting the schedule runs an incremental sync immediately. Check the project's automatic repair settings first. Stop the schedule in the console before switching projects. Closing the browser tab leaves the host running. Press `Ctrl+C` in the terminal to stop the host and its managed daemon. For unattended startup use the service instructions below.

Use **Projects** to return to a saved project. Open a trusted existing configuration by passing its absolute path to the Windows launcher or `./lethewake.sh --config /absolute/path/project.json`. Review the [field guide](docs/CONNECTIONS.md) for credential rotation, host permissions, V1 migration, rollback and setup from source. See [START.md](deploy/START.md) for paths and commands.

### Build from source

**You can explore the console and run a sample sync without a database.** The repository includes example pipelines for work orders and inventory transactions. The test below supplies its own data.

Start the Web host and open its URL in a browser. Opening `wwwroot/index.html` directly bypasses the APIs that serve pipeline settings and run history. You only need the .NET SDK and a browser for this walkthrough. Node.js is used later for the frontend tests.

**To use the console in English**, select **EN** in the top right. The sample configuration defaults to Chinese. You can also set `"Language": "en-US"` in your local copy to change the default.

### Windows

1. **Get the source.** Select **Code → Download ZIP** on GitHub and extract the archive, or use an existing Git checkout.
2. **Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).** Check [global.json](global.json) for the required version. Building from source requires the SDK even if you already have the runtime.
3. **Open PowerShell in the repository root.** In File Explorer, open the folder containing `README.md`, `LetheWake.slnx`, `configs`, and `src`. Type `powershell` in the address bar and press Enter. Run the commands below from this folder.
4. **Check the SDK and build the solution.** The first build usually needs internet access to restore dependencies. Wait for the build to finish with zero errors.

   ```powershell
   dotnet --version
   dotnet build LetheWake.slnx -c Release
   ```

5. **Make a local configuration file.** This copies the [sample configuration](configs/lethewake.sample.json) to `configs/local.demo.json` if the file does not already exist. The console saves edits to this copy.

   ```powershell
   if (-not (Test-Path -LiteralPath 'configs/local.demo.json')) {
       Copy-Item -LiteralPath 'configs/lethewake.sample.json' -Destination 'configs/local.demo.json'
   }
   ```

6. **Start the Web console.** Once the terminal displays the listening address, open <http://127.0.0.1:5080/>.

   ```powershell
   dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
   ```

Open **Pipelines**. With a fresh copy of the sample configuration, you should see `mes_work_order` and `wms_inventory_log`. Those names confirm that the console can read your configuration. No sync has run yet, so an empty history and **Daemon not connected** are expected.

**Keep the terminal open while using the console.** Press `Ctrl+C` to stop the service. To restart it later, repeat step 6 from the same folder. If you updated the source, rerun step 4 first.

### Linux

Install a .NET 11 SDK compatible with [global.json](global.json), open a terminal in the repository root, and run the following commands.

```bash
dotnet --version
dotnet build LetheWake.slnx -c Release
test -e configs/local.demo.json || cp configs/lethewake.sample.json configs/local.demo.json
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

Open <http://127.0.0.1:5080/> on the same machine. This address only accepts local connections. For a remote server, see [Deployment](#deployment).

### Run your first sync without a database

Leave the console running. Open a second terminal in the repository root and run this test on Windows or Linux after building the solution.

```bash
dotnet test tests/LetheWake.Tests -c Release --no-build --filter "FullyQualifiedName~RunTableSyncAsync_FullAndIncremental"
```

**One passing test** means you ran both a full sync and an incremental sync. The [test](tests/LetheWake.Tests/SyncEngineServiceTests.cs) starts with five rows and a batch size of two, so the full sync writes three batches and triggers one materialized view refresh. The incremental run reads two changes and saves log sequence `99`.

The test uses the real sync engine, a temporary SQLite database, and simulated responses from the source and Doris. **The run uses its own state store, so it will not appear in your console history.** Open the [SVG library](http://127.0.0.1:5080/visuals.html) to see how the console displays partition differences and upstream dependencies with sample data.

### Set up with a coding assistant

If your coding assistant can read local files and run commands, open the project folder and give it the following prompt. The walkthrough needs no database credentials.

```text
Help me run LetheWake locally with the sample configuration in this repository.

Read README.md and global.json, then check the current directory and .NET SDK version.
Build LetheWake.slnx in Release mode and start the Web console with a local copy of the sample configuration.
Keep any personal configuration files intact. Create a separate demo file if necessary.
Verify that the console lists the work order and inventory pipelines, then run the full and incremental sync test in the README.
Do not connect to business databases or write to them. Give me the console URL, the test result, and instructions for stopping and restarting the service.
```

### Troubleshooting startup

| Symptom | What to check |
| --- | --- |
| `dotnet` is missing or no compatible SDK is found | Reopen the terminal, run `dotnet --list-sdks` from the repository root, and compare the installed versions with `global.json`. |
| NuGet restore fails | Start with the first restore error. Check the package sources and network connection, then restore before rebuilding. |
| The executable or configuration file cannot be found | Verify that you built with `-c Release` and that `configs/local.demo.json` exists under the current directory. |
| The browser cannot connect or the port is in use | Check the address printed by the Web host. If port 5080 is busy, change it to 5081 in both the startup command and the browser URL. |
| The console opens but shows no runs or heartbeat | The Web host and the sync daemon run separately. Opening the console does not start the daemon or sync any tables. |
| Pipeline names appear but previews fail | Names come from the configuration file. Source samples and wide table previews require access to the corresponding database. |

<a name="connections"></a>

## Configure connections and prepare your databases

**If you see three `missing_secret_env` messages, the Web host is already running.** The sample names two sources and a destination but supplies no credentials. You can skip this step to explore the UI or run the offline test. For your first real sync, use test databases and a copy such as `configs/local.demo.json`.

### Set up a connection in the browser

1. Open `http://127.0.0.1:5080/` on the machine running the Web host. Click **Manage connections** in the top right, or run **Test connections** and select **Configure connection** on a missing-credentials result. This editor requires local access and configuration editing to be enabled.
2. For the sample, edit `mes_oracle` or `wms_mysql`, then `Doris`. To try one source, configure just that source and the destination. The overview checks every configured connection, so unused examples may still report errors. Run only your chosen pipeline.
3. Select **Encrypted on this computer** and enter your actual settings and password. **Test connection** checks the draft without saving or syncing. Click **Save connection** and confirm. Reopen it with **Keep current credentials** to test the saved settings. Re-enter credentials to replace them. The stored password is never displayed.
4. Open your pipeline under **Pipelines** and inspect **Schema** and **Preview**. A successful connection test checks sign-in. Verify table reads, load permissions, partition replacement and view refresh separately.

| Connection | Example entries | What to verify |
| --- | --- | --- |
| Oracle | `oracle.example.com`, `1521`, `ORCLPDB1`, `mes_ro` | Enter the service name by default. Select **Use SID** only if your DBA provided a SID. Set the table owner `MES` in the pipeline. |
| MySQL | `mysql.example.com`, `3306`, `wms`, `wms_ro` | The database is the default when no schema is specified. Check the actual port. |
| Doris | Query host `fe.example.com`, query port `9030`, FE HTTP URL `http://fe.example.com:8030`, database `ods_mfg`, dedicated writer account | Replace the example IPs and user. Separate multiple FE URLs with commas. Confirm Stream Load can reach the BE nodes. Check `BeHttpEndpoints` when using direct BE connections. |

| Oracle | MySQL |
| :---: | :---: |
| [![Configure Oracle service name and account](docs/screenshots/en/connections.jpg)](docs/screenshots/en/connections.jpg) | [![Configure MySQL database and account](docs/screenshots/en/mysql.jpg)](docs/screenshots/en/mysql.jpg) |

Local storage writes a reference starting with `LETHEWAKE_LOCAL_` into `ConnectionStringEnv` or `PasswordEnv`. LetheWake resolves it from encrypted records in the running account's local application data directory. It leaves system environment variables unchanged. Use the same machine, OS account and configuration file for the Web host, CLI and daemon. Optionally set `LETHEWAKE_CREDENTIAL_HOME` to the same absolute path before starting each process. Protect that directory and its key. Never commit or share them. Reconfigure credentials when moving to a different account or machine. For containers, shared hosts or separate service accounts, consider environment variables supplied by your deployment.

### Use existing environment variables

The source variables contain **full connection strings**. The Doris variable contains **only the password**. Select **Use environment variables** and enter the variable name in the console. In Windows PowerShell 5.1, run the commands below from the repository root in the same terminal. Supply the real values at the prompts. Stop an existing Web host with `Ctrl+C` first. Skip the line for any unused source.

| Variable | Value format |
| --- | --- |
| `MES_ORACLE_CONN` | `User Id=mes_ro;Password=<password>;Data Source=oracle.example.com:1521/ORCLPDB1;` |
| `WMS_MYSQL_CONN` | `Server=mysql.example.com;Port=3306;Database=wms;User ID=wms_ro;Password=<password>;` |
| `DORIS_PASSWORD` | Doris account password only |

```powershell
$env:MES_ORACLE_CONN = (Get-Credential -UserName 'MES_ORACLE_CONN' -Message 'Paste the full Oracle connection string into the password field').GetNetworkCredential().Password
$env:WMS_MYSQL_CONN = (Get-Credential -UserName 'WMS_MYSQL_CONN' -Message 'Paste the full MySQL connection string into the password field').GetNetworkCredential().Password
$env:DORIS_PASSWORD = (Get-Credential -UserName 'DORIS_PASSWORD' -Message 'Enter the Doris password').GetNetworkCredential().Password
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

These values apply to the current PowerShell session and subsequently launched child processes. Configure other shells, Windows services and Linux daemons separately and restart them. See [Deployment](#deployment) for a Linux environment file. Set the Doris query and HTTP addresses separately. Keep actual credentials out of issues, screenshots and version control.

### Prepare Oracle

Ask your DBA for the service name, listener address and port, schema and table names. Confirm connectivity from the host running LetheWake. The following grants assume an existing dedicated account `MES_RO`. Have an authorized DBA substitute the actual names and run them in the correct PDB.

```sql
GRANT CREATE SESSION TO MES_RO;
GRANT SELECT ON MES.WORK_ORDER TO MES_RO;
```

- **Full and timestamp-based syncs**. The default `UpdateTime` strategy needs no materialized view log. Verify that `MES.WORK_ORDER` has a stable key `ORDER_ID`, an immutable partition timestamp `CREATE_TIME` and an `UPDATE_TIME` that changes on every edit. The example also reads `PRODUCT_ID`, `LINE_ID`, `QTY` and `STATUS`. Match the actual identifier case. Verify that the sync account can see the columns, primary key metadata and sample rows. Evaluate an index on the update timestamp for your workload.
- **Optional OracleMlog**. For hard deletes, have the DBA check existing materialized view logs and their consumers first. Follow [Oracle log setup](#oracle-mlog) to verify the primary key, sequence and additional partition column, and configure the actual log table name. Grant read access to the log table for cross-schema reads. Leave automatic cleanup off. Timestamp-based sync accounts need no delete privilege. See [Oracle's log documentation](https://docs.oracle.com/en/database/oracle/oracle-database/19/sqlrf/CREATE-MATERIALIZED-VIEW-LOG.html).

### Prepare MySQL

Ask the DBA to confirm the port and database and provision a dedicated account for the actual sync host. This example assumes the account already exists. Replace `sync-host.example.com` with the host part of that MySQL account.

```sql
GRANT SELECT ON `wms`.`inventory_log` TO 'wms_ro'@'sync-host.example.com';
```

- Check that the account can read `wms.inventory_log` and see the column and primary key metadata. The sample uses `id`, `create_time`, `update_time`, `warehouse_id`, `sku_code` and `delta_qty`. Keep the primary key `id` and partition timestamp `create_time` stable. Have the application update `update_time` on every edit.
- Timestamp-based MySQL sync requires neither binlog nor replication privileges. The sample uses a 120-second lookback. Adjust `LookbackSeconds` for transaction delays and verify time zones and timestamp precision. Use daily checks to detect hard deletes and missed edits. See [MySQL GRANT](https://dev.mysql.com/doc/refman/8.4/en/grant.html).

For either source, run a full sync on a test table. Change one row and its update timestamp, run an incremental sync, and check that row in Doris. Finish with a read-only partition check. For custom tables, review the table names, columns, checksums, destination and downstream views in [Sync your own table](#sync-table).

<a name="plugins"></a>

## Build a plugin

You can add a source, normalize status codes from different systems, or write to a new destination. Each of these steps has its own plugin interface. Oracle, MySQL, and Doris connectors ship with the host. **Existing configurations still work, and the first startup needs no plugin directory.**

Start with the [file sync example](samples/plugins/lethewake.v2.json). It runs entirely on local files. Follow the [SDK guide](docs/plugins/SDK.md) to prepare the local NuGet packages and templates, then create three standalone projects outside this repository.

| Template | Example | What it does |
| --- | --- | --- |
| `lethewake-source` | [Order file source](samples/plugins/Example.Orders/) | Reads orders from NDJSON one line at a time and keeps track of how much of the file it has processed. |
| `lethewake-transform` | [Status mapping](samples/plugins/Example.Status/) | Maps `N`, `P`, and `S` to `new`, `paid`, and `shipped`. |
| `lethewake-sink` | [Local ledger](samples/plugins/Example.Audit/) | Stores results by order ID and looks up the original batch receipt after an interruption. |

The first full sync writes five orders. Append two more and run an incremental sync. The ledger should now contain seven orders. Run it again without appending anything and the count should stay at seven. You can also configure this pipeline in the Web console and preview the transformed rows before running it.

**Operators must explicitly enable each plugin.** Record the package version and digest in the plugin lock file, then restart the host. Plugins share the host process, so load only trusted local packages. See [Plugin operations](docs/plugins/OPERATIONS.md) for migration, commands, compatibility, and rollback.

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

<a name="screenshots"></a>

## Explore the Web console

The screenshots show the English interface with sample data. Click any image to open it at full size.

| Pipelines | Partition checks |
| :---: | :---: |
| [![Six Oracle and MySQL pipelines with rows written, run status, and partition checks](docs/screenshots/en/pipelines.jpg)](docs/screenshots/en/pipelines.jpg) | [![Work order checks showing a 47-row discrepancy on December 11 and a December 10 repair awaiting verification](docs/screenshots/en/inspections.jpg)](docs/screenshots/en/inspections.jpg) |

| Wide tables | SVG library |
| :---: | :---: |
| [![A wide table with two upstream tables, their check results, and sample rows](docs/screenshots/en/wide-table.jpg)](docs/screenshots/en/wide-table.jpg) | [![Console wordmark and icons for tasks, partitions, and data sync](docs/screenshots/en/visuals.jpg)](docs/screenshots/en/visuals.jpg) |

1. In **Overview**, select a table to see its source, Doris destination, and downstream wide tables. Choose a date to inspect row counts and checksums.
2. In **Pipelines**, add or edit a pipeline, inspect the source schema, preview rows, and review the suggested Doris DDL.
3. Run a full sync, an incremental sync, or **Check only**. If the check finds a discrepancy, confirm the destination table and date before rebuilding that day's partition.
4. In **Wide tables**, review upstream tables and SQL, deploy or refresh materialized views, or run configured Doris scripts.
5. Open **Tasks**, **Logs**, or **Config** in the top right to track progress, cancel a job, or check which configuration version the daemon is using.
6. Open the [SVG library](http://127.0.0.1:5080/visuals.html) from the footer to browse and download icons by purpose. See [symbols.svg](src/LetheWake.Host.Web/wwwroot/symbols.svg), [visuals.js](src/LetheWake.Host.Web/wwwroot/visuals.js), and [visuals.css](src/LetheWake.Host.Web/wwwroot/visuals.css) for the icons, data flow diagrams, and partition views.

The console supports English and Chinese, light and dark themes, and serves its assets locally. **You can browse the overview and pipeline list without connecting to your databases.** Testing connections, reading schemas and samples, previewing wide tables, and running syncs all access the relevant databases.

<a name="sync-table"></a>

## Sync your own table to Doris

Start with a test table you can recreate. We'll use the work order table from the sample configuration. A **pipeline** defines where to read a table, where to write it, and how to sync it.

| Name in the sample | Where to use it |
| --- | --- |
| `MES.WORK_ORDER` | Source table in Oracle |
| `ods_mes_work_order` | Destination table in Doris |
| `mes_work_order` | Pipeline name to select in the Web console or pass to `--table` on the command line |

**If you're upgrading from an earlier version, read the [upgrade and rollback guide](deploy/UPGRADE.md) first.** LetheWake now checks both the pipeline ID and the table mapping. A matching name in an older configuration is no guarantee that you can reuse the saved sync position.

1. **Set up the configuration and connections.** Make a copy of [lethewake.sample.json](configs/lethewake.sample.json) and keep the tables you want to try along with their sources. The sample reads the connection strings and Doris password from environment variables. If you're only using Oracle, you can remove the MySQL table and source from your copy. The `check` command tests every configured source.
2. **Choose the key columns.** In this example, `ORDER_ID` identifies a work order and `CREATE_TIME` determines its daily partition. The full key in Doris is `(ORDER_ID, CREATE_TIME)`. Choose a partition column whose value never changes after the row is created. Reserve `UPDATE_TIME` for incremental reads.
3. **Decide what to compare.** The sample compares total production quantities using `QTY` and computes a checksum from `ORDER_ID` and `STATUS`. To detect manual edits to other fields, add those fields to `ChecksumColumns`.
4. **Preview the data and create the table.** Open **Pipeline details** and check the columns, dates, Chinese characters, and decimal precision in the sample. Review the generated DDL, then create the destination table in Doris. See the [example work order table and asynchronous materialized view](configs/doris-4.0-ddl-template.sql). To try syncing just one table, clear `DownstreamMaterializedViews` and `WideTables` in your copy of the configuration. Add them back after you create the view.
5. **Run a full sync first.** Once it finishes, edit a work order in the test database and update its `UPDATE_TIME` at the same time. Run an incremental sync, then look up the work order in Doris to verify that the changes arrived.
6. **Try a read-only partition check.** In the test database, choose a work order created in the last few days. Change only `STATUS` and leave `UPDATE_TIME` untouched. Select **Check only** in the Web console. If the report shows a mismatch for that day, select **Rebuild** on that day's row and confirm the date. Run the check again to verify that the mismatch is gone.

**A full sync writes rows using the full key. Extra rows in the destination table can remain.** If someone deletes a source row, use a daily partition check to find the mismatch, then rebuild the affected partition. LetheWake skips daily checks for tables without a partition column. You'll need to verify those tables separately.

### Run the same steps from the command line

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

## What happens during a sync

Here's how data flows in the current version. Doris stores the business data. A separate SQLite database tracks the progress of each batch.

```mermaid
flowchart LR
    O[Oracle] --> L[LetheWake]
    M[MySQL] --> L
    L -->|Stream Load| D[Doris base tables]
    D --> V[Materialized views and wide tables]
    L <-->|Batches and progress| S[(SQLite)]
```

LetheWake can write a table in many batches. Suppose the first few batches finish and the network drops just after LetheWake sends the last one. Did Doris receive it? Before sending each batch, LetheWake records its label, range, row count, and digest. On the next run, LetheWake looks up the result using the original label. Even if Doris reports `VISIBLE`, LetheWake keeps the previous sync position until it can verify the row count.

Once all batches are visible, the row counts match, and the filtered row count is zero, LetheWake saves the new sync position in local SQLite together with pending source acknowledgments and downstream refresh tasks. If the process exits at that point, the next sync resumes unfinished work. If a multi-step SQL script stops partway through, rerunning completed steps can duplicate their effects. You'll need to verify the results manually.

To rebuild a partition, LetheWake first loads that day's data into a temporary partition and compares it with the source. It replaces the live partition only if the data matches, then checks the live partition again. The Web console keeps the original mismatch visible so you can compare it with the verification result.

## What's in the repository

| Component | What it does |
| --- | --- |
| [CLI and daemon](src/LetheWake.Host.Cli/) | Run one-off syncs, previews, and partition checks, or schedule recurring jobs |
| [Web console](src/LetheWake.Host.Web/) | Manage pipelines, review differences, and run tasks in a browser. The frontend uses native JavaScript modules |
| [Standalone watchdog](src/LetheWake.Host.Watchdog/) | Monitor heartbeats and task progress. Send alerts if the main process exits or stops making progress for too long |
| [Data structures and interfaces](src/LetheWake.Contracts/) | Define source tables, read ranges, sync positions, batch receipts, and recovery records |
| [Sync engine](src/LetheWake.Core/) | Read and write data in chunks, reconcile partitions, recover interrupted syncs, and trigger downstream operations |
| [Database adapters](src/Adapters/) | Connect to Oracle, MySQL, Doris, and local SQLite |
| [Plugin host](src/LetheWake.PluginHost/) · [SDK](sdk/) | Load enabled packages, isolate dependencies, and provide development templates and contract tests |
| [Tests](tests/LetheWake.Tests/) | Cover simulated source databases, Doris load responses, partition rebuilds, and [process restarts](tests/LetheWake.RecoveryProbe/) |

## Where to start reading the code

To see how a full sync leads into an incremental sync, open the first test in [SyncEngineServiceTests.cs](tests/LetheWake.Tests/SyncEngineServiceTests.cs) and set a breakpoint in [RunTableSyncAsync](src/LetheWake.Core/SyncEngineService.cs). This is the 5-row work order example you ran earlier. The `watermark` you'll see throughout the code is the last confirmed sync position. It can be a timestamp or a log sequence number.

To work on the Web console, start with [index.html](src/LetheWake.Host.Web/wwwroot/index.html) and [app.js](src/LetheWake.Host.Web/wwwroot/app.js). For example, why might **Overview** flag a mismatch when both sides have the same row count for a day? Compare [model.js](src/LetheWake.Host.Web/wwwroot/model.js) with the [frontend tests](tests/web-console.test.mjs). Both English and Chinese strings live in [Localization](src/LetheWake.Core/Localization/).

To add a source database, start with [`ISourceAdapter`](src/LetheWake.Contracts/Interfaces.cs) and the [MySQL implementation](src/Adapters/LetheWake.Sources.MySql/MySqlSourceAdapter.cs). Keep database drivers and connection logic in the adapter. The sync engine depends only on Contracts and uses `SplitSpec` to describe the range to read. Dialect-specific writers in [Translation](src/LetheWake.Core/Translation/) generate the SQL. [Architecture tests](tests/LetheWake.Tests/ArchitectureTests.cs) enforce the dependency rules and restrict where SQL can appear.

To develop a plugin, start with the [shared interfaces](src/LetheWake.Contracts/Plugins/V1/PluginContracts.cs) and [optional capabilities](src/LetheWake.Contracts/Plugins/V1/OptionalCapabilities.cs). A sink exposes a write session through `ISinkConnector`. The session encodes and writes batches and verifies each write using the original batch label. You can still inject the existing [`IDorisSink`](src/LetheWake.Contracts/Interfaces.cs). A sink that accepts writes may lack support for atomic partition replacement or materialized view refreshes. The Web console and CLI use each sink's capabilities to determine which operations are available.

<details>
<summary>How can LetheWake detect a status change when the work order count and total output match?</summary>

Suppose the source and Doris each have 100 work orders with a total output of 500, but their hashes differ because the hash includes the work order status. To try this case, add the following method to the [`PartitionDifferTests`](tests/LetheWake.Tests/PartitionDifferTests.cs) class.

```csharp
[Fact]
public void Diff_DetectsChangedStatusWhenTotalsMatch()
{
    var day = new DateOnly(2026, 12, 1);
    var source = new PartitionFingerprint(day, 100, 500m, HashChecksum: 101);
    var target = new PartitionFingerprint(day, 100, 500m, HashChecksum: 102);

    var diff = Assert.Single(PartitionDiffer.Diff([source], [target]));

    Assert.Equal(day, diff.PartitionDay);
    Assert.Equal("HashChecksumMismatch", diff.Reason);
}
```

```bash
dotnet test tests/LetheWake.Tests -c Release --filter "FullyQualifiedName~PartitionDifferTests"
```

With the new test in place, you should see **2 tests pass**. The values `101` and `102` stand for the hashes already computed on each side. Set them to the same value and rerun the tests. `Assert.Single` will fail because no difference was detected. Restore the original values and the test will pass again.

To trace how LetheWake computes the hash, follow `ChecksumColumns` from the [sample configuration](configs/lethewake.sample.json) to the [partition fingerprint SQL writer](src/LetheWake.Core/Translation/FingerprintSqlWriter.cs).

</details>

<details>
<summary>Find the implementation and tests for a feature</summary>

| Question | Implementation | Tests |
| --- | --- | --- |
| Why do I need to reinitialize after changing the destination table? | [Pipeline identity and mapping](src/LetheWake.Core/Planning/TablePlan.cs) | [PipelineStateTests](tests/LetheWake.Tests/PipelineStateTests.cs) |
| What happens if one batch finishes while another is still running? | [Batch transfer and confirmation](src/LetheWake.Core/Pipeline/TransferPipeline.cs) | [BatchSafetyTests](tests/LetheWake.Tests/BatchSafetyTests.cs) |
| How does LetheWake detect a work order status change that a sync missed? | [Partition comparison](src/LetheWake.Core/PartitionDiffer.cs) | [PartitionDifferTests](tests/LetheWake.Tests/PartitionDifferTests.cs) |
| How does recovery work if the connection drops during partition replacement? | [Partition rebuilds](src/LetheWake.Core/Reconciliation/PartitionRepair.cs) | [PartitionRecoveryTests](tests/LetheWake.Tests/PartitionRecoveryTests.cs) |
| What if the process exits after writing to the base table but before refreshing the view? | [Saving and resuming downstream tasks](src/LetheWake.Core/Recovery/DownstreamWork.cs) | [ProcessRecoveryTests](tests/LetheWake.Tests/ProcessRecoveryTests.cs) |
| Where can I change how the console displays mismatches? | [Frontend state logic](src/LetheWake.Host.Web/wwwroot/model.js) · [Overview](src/LetheWake.Host.Web/wwwroot/overview.js) | [Web console tests](tests/web-console.test.mjs) |

</details>

### Run the tests

The earlier sync example ran just one test. To check the whole project, run both commands from the repository root. Some .NET tests start a temporary HTTP server on your machine. The Web console tests require Node.js and run without installing any npm packages.

```bash
dotnet test LetheWake.slnx -c Release
node --test tests/web-console.test.mjs
```

To see what happens if the process exits abruptly after a write, look at the [process recovery tests](tests/LetheWake.Tests/ProcessRecoveryTests.cs). They terminate a dedicated child process at a specified step and restart it with the same SQLite state database. The test harness simulates the results of remote writes and refreshes.

<details>
<summary>Run MySQL 8.4 and Doris 4.1.3 locally with Docker</summary>

The [local Docker Compose file](deploy/docker-compose.synthetic.yml) starts only the two database services. To try a real sync, you'll also need to create tables, load sample data, and adjust the connection addresses. The default host ports are `13306` for MySQL, `18030` for Doris FE HTTP, `18040` for BE HTTP, and `19030` for Doris queries.

```bash
docker compose -f deploy/docker-compose.synthetic.yml up -d
```

</details>

<a name="deployment"></a>

## Deployment and daily operations

For occasional local syncs, use the commands above. To run on a schedule, start the daemon as a separate process. This command uses the config path and pipeline name from the earlier Bash example to run incremental syncs every 60 seconds and partition checks every 30 minutes.

```bash
lethewake daemon --config "$CFG" --table "$TABLE" --interval-seconds 60 --inspect-minutes 30
```

Omitting `--table` includes every table in the configuration. Initialize each table first. By default, `HotWindowDays` covers the last 7 days, including today. To check older data in rotation, set `ColdStartDay` and specify how many days to check per run in `ColdDaysPerRun`. Once the checks reach the most recent date, they start over at the original date.

If the Web console and daemon manage the same tables, point both to the same config file and use absolute paths for `StateDbPath` and `Logging.LogDirectory`. Processes that share a state directory use a lock to prevent concurrent writes to the same destination table. That lock cannot coordinate writes across machines with separate state directories.

When you save changes in the Web console, the daemon checks for a new configuration at the start of its next cycle. If you change the project name, state database path, heartbeat path, or logging settings, follow the restart instructions in the console.

**When you first connect your own databases, keep partition checks read-only and retain the source logs.** Verify the backfill results before enabling automatic repairs. Expand the sections below as needed. For migration, replay, and rollback instructions for existing deployments, see the [upgrade guide](deploy/UPGRADE.md).

<details>
<summary>Connections and the starting point for the first sync</summary>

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

</details>

<a name="oracle-mlog"></a>

<details>
<summary>Oracle change logs and deletes</summary>

Use `UpdateTime` for tables where every change reliably updates the same timestamp column. This method can miss transactions that commit after the lookback window, manual edits that leave the timestamp unchanged, and physical deletes. Use historical partition checks or change logs to catch them.

`OracleMlog` reads bounded ranges of log entries by sequence number and uses the full destination key for updates and deletes. In this example, `ORDER_ID` is the source primary key and `CREATE_TIME` is an immutable partition column outside that key. After verifying these assumptions, the DBA can create the log with the following statement.

```sql
CREATE MATERIALIZED VIEW LOG ON MES.WORK_ORDER
WITH PRIMARY KEY, SEQUENCE (CREATE_TIME) INCLUDING NEW VALUES;
```

Set `OracleMlogTable` and verify the last sequence number processed. Long-running transactions, rollbacks, and sequence allocation across tables can leave gaps. When LetheWake encounters a gap, it stops advancing the checkpoint and pauses log cleanup. Only consider enabling both `DedicatedOracleMlog` and `PurgeOracleMlogAfterSync` once you have confirmed that LetheWake has exclusive use of the log and that you can replay it. See [Oracle log pilot and rollback criteria](deploy/UPGRADE.md).

</details>

<details>
<summary>Publishing, Linux services, and Windows hosting</summary>

### Publishing

Run these PowerShell commands from the repository root to publish self-contained Linux x64 packages. The destination host needs ICU, time zone data, and native system libraries. No separate .NET installation is required. Keep `wwwroot/` with the Web package.

```powershell
$publish = @(
    '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=false'
)
dotnet publish src/LetheWake.Host.Cli @publish -p:LetheWakeTargets=all -o artifacts/linux-x64-cli
dotnet publish src/LetheWake.Host.Web @publish -p:LetheWakeTargets=all -o artifacts/linux-x64-web
dotnet publish src/LetheWake.Host.Watchdog @publish -o artifacts/linux-x64-watchdog
```

For the CLI and Web packages, you can set `LetheWakeTargets` to `mysql+doris` or `oracle+doris`. The first excludes the Oracle driver. The second excludes the MySQL source adapter but keeps MySqlConnector for Doris queries. Watchdog has no database adapter dependencies.

### Linux

Copy the contents of all three publish directories to `/opt/lethewake/`. If you deploy the Web console, include the entire `wwwroot/` directory. Mark the deployed binaries as executable. Give the service account read access to the config file and write access to the state and log directories. Saving changes in the Web console also requires write access to the config directory.

| Path | Purpose |
| --- | --- |
| `/etc/lethewake/lethewake.json` | A copy of the [sample configuration](configs/lethewake.sample.json) adapted to your environment |
| `/etc/lethewake/secrets.env` | Environment file for the services. Restrict access to the service account with mode `600`. |
| `/var/lib/lethewake/lethewake.state.db` | `StateDbPath`. The same directory holds the lock files and the default heartbeat file. |
| `/var/log/lethewake` | `Logging.LogDirectory`. The main process, Web console, and Watchdog each write separate logs. |

Adapt this environment file to the sources you use. Quote each connection string in full so Bash treats spaces and semicolons as part of the value. Alerts are off by default. To enable them, set `Alerts.Channel` to a channel such as `WeCom`, `DingTalk`, or `Feishu` and set `WebhookUrlEnv` to the name of the environment variable that holds the webhook URL.

```bash
MES_ORACLE_CONN='User Id=mes_ro;Password=<replace-me>;Data Source=10.0.0.10:1521/ORCL;'
WMS_MYSQL_CONN='Server=10.0.0.20;Port=3306;Database=wms;Uid=wms_ro;Pwd=<replace-me>;'
DORIS_PASSWORD='<replace-me>'
LETHEWAKE_ALERT_WEBHOOK='<replace-me>'
```

For manual runs, use an account that can read this file. Match the time zone to the business time zone of the source data. This example starts the Web console from the installation directory and binds it only to the loopback address. For remote access, route requests through an authenticating proxy in your deployment environment.

```bash
cd /opt/lethewake
export PATH="$PWD:$PATH"
export TZ=Asia/Shanghai
set -a
source /etc/lethewake/secrets.env
set +a
./lethewake-web --config /etc/lethewake/lethewake.json --urls http://127.0.0.1:5080
```

**Before enabling systemd, initialize all configured tables and stop any daemon you started manually.** The [main service](deploy/lethewake.service) runs syncs every 60 seconds and partition checks every 30 minutes for all configured tables. Run these commands from the directory containing `deploy/`.

```bash
sudo cp deploy/lethewake.service deploy/lethewake-notify@.service \
  deploy/lethewake-watchdog.service deploy/lethewake-watchdog.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now lethewake.service lethewake-watchdog.timer
sudo systemctl status lethewake.service
sudo systemctl list-timers lethewake-watchdog.timer
sudo journalctl -u lethewake.service -f
```

The [timer](deploy/lethewake-watchdog.timer) runs an [independent check](deploy/lethewake-watchdog.service) every minute. If the main service enters the failed state, the [failure notification unit](deploy/lethewake-notify@.service) reads the last 30 lines of the service journal and calls `notify-crash`. These units do not include a service for the Web console.

### Windows

Replace `linux-x64` with `win-x64` in the publish arguments and use separate output directories. Use Task Scheduler or NSSM to keep the process running. [install-windows-service.ps1](deploy/install-windows-service.ps1) only checks the executable and prints suggested commands. Use your chosen hosting tool to register the process.

```powershell
C:\opt\lethewake\lethewake.exe daemon --config C:\opt\lethewake\lethewake.json --interval-seconds 60 --inspect-minutes 30
```

</details>

<details>
<summary>Command reference for the CLI, Watchdog, and Web API</summary>

### CLI and Watchdog

Pass `--lang zh-CN` or `--lang en-US` to the CLI to select a language. Exit code `0` means success, `1` means execution failed, `2` indicates invalid arguments or configuration, and `130` means cancellation. **A successful partition check can still report discrepancies or skipped items.** Review the discrepancy count and the results of any follow-up checks in the report.

```text
lethewake check          --config <path>
lethewake describe       --config <path> [--table <table-name>] [--ddl]
lethewake preview        --config <path> [--table <table-name>] [--limit 20]
lethewake sync-full      --config <path> [--table <table-name>]
lethewake sync-inc       --config <path> [--table <table-name>]
lethewake inspect        --config <path> [--table <table-name>] [--no-heal | --heal]
lethewake pending        --config <path> [--table <table-name>]
lethewake confirm-script --config <path> --table <table-name> --operation <operation-id> --mapping <mapping-hash> --confirm-applied
lethewake daemon         --config <path> [--table <table-name>] [--interval-seconds 60] [--inspect-minutes 30]

lethewake-watchdog check        --config <path>
lethewake-watchdog daemon       --config <path> [--interval-seconds 60]
lethewake-watchdog notify-crash --config <path> [--unit lethewake.service] [--reason <reason>] [--log-tail-lines 30]
```

### Web API

The table below covers the shared endpoints and configuration changes for the V1 sample. For V2 configurations, manage connections, pipelines, and wide tables at `/api/v2/connections`, `/api/v2/pipelines`, and `/api/v2/wide-tables`. To edit a resource, get the current versions from `GET /api/plugins` and send `If-Match: "<configVersion>"` and `X-Catalog-Version: <catalogVersion>` with your request.

When using the original table or task endpoints with external providers or transforms, include `X-LetheWake-Format: 2`. The Web console sends this header automatically. See the [V2 API reference](docs/plugins/OPERATIONS.md#web-api) for details.

| Purpose | Endpoints |
| --- | --- |
| Overview and configuration | `GET /api/overview`, `GET /api/config/sanitized` |
| Connectivity, monitoring, and alerts | `POST /api/check`, `POST /api/watchdog/check`, `POST /api/alerts/test` |
| Pipelines (V1 edits) | `GET /api/tables`, `POST /api/tables`, `PUT /api/tables/{name}`, `DELETE /api/tables/{name}` |
| Schema and sample data | `GET /api/tables/{name}/describe`, `GET /api/tables/{name}/preview` |
| Background tasks | `POST /api/tasks/run`, `GET /api/tasks`, `POST /api/tasks/{taskId}/cancel` |
| Manual confirmation | `POST /api/tables/{name}/pending/{id}/confirm-script` with request body `{"mappingHash":"<current-mapping-hash>","confirmedApplied":true}` |
| Sync and partition check history | `GET /api/history/sync?onlyFailed=true`, `GET /api/history/inspect?onlyMismatch=true`. Both accept `table` and `limit`. |
| Logs | `GET /api/logs` accepts `source`, `level`, `search`, and `lines`. |
| Wide tables (V1 edits) | `GET /api/wide-tables`, `POST /api/wide-tables`, `PUT /api/wide-tables/{name}`, `DELETE /api/wide-tables/{name}` |
| Wide table definitions and previews | `GET /api/wide-tables/{name}/ddl`, `GET /api/wide-tables/{name}/preview` |
| Deployment and execution | `POST /api/wide-tables/{name}/deploy`, `POST /api/wide-tables/{name}/run` |
| Wide table status and history | `GET /api/wide-tables/doris-status`, `GET /api/history/wide-tables?name={name}` |

To run a read-only partition check on one table, send the following request body to `POST /api/tasks/run`. A `202` response means the server accepted the task. Use `GET /api/tasks` to check whether it completed.

```json
{
  "action": "inspect-readonly",
  "tableName": "mes_work_order"
}
```

</details>

<details>
<summary>Troubleshooting sync and recovery by error code</summary>

First, run `lethewake pending --config <config-path>` to review any unimported legacy progress, the current mapping, unfinished batches, and pending work. Preserve the original labels and state database while you investigate the stage that failed.

| Symptom or error code | Next step |
| --- | --- |
| `initialization_required` | Verify the current source and destination. Initialize new tables first. For existing tables, review the [migration requirements](deploy/UPGRADE.md) first. |
| `load_pending`, `load_count_unverified` | Check the status and row count using the original label. To retrieve row counts from Doris history, enable BE recording in advance, confirm FE collection and permissions, and set `Doris.ReadStreamLoadHistory=true`. History records may take time to appear. |
| `mapping_has_unfinished_work` | Restore the original configuration, review the batches and pending work, and finish them before changing the mapping. |
| `manual_review_required` | Check each downstream script to verify that it ran in full. Run `confirm-script` only after verification. The command only records the result. |
| `target_busy`, `budget_busy` | Check for tasks sharing the state directory and wait for the current holder to finish. Lock files persist, so their presence alone cannot tell you whether a process is still running. |
| `source_schema_changed` | Use `describe` to compare columns, precision, scale, and destination DDL. Changing `ExpectedSchemaFingerprint` cannot override schema checks against saved progress. |
| `mlog_sequence_gap` | Wait for open transactions to finish, then check again. For a permanent gap, reconcile the data first, verify the range you can replay, and rebuild the affected data. |
| Heartbeat is active but the task has stalled | Check the active table, current stage, and time of last progress. The defaults are 10 seconds for `HeartbeatIntervalSeconds`, 300 seconds for a stale heartbeat, and 600 seconds for a task with no progress. |
| Dates are shifted or incremental syncs miss rows | Compare the source database's business time, host time zone, timestamp precision, and lookback window. Pay particular attention to how the source interprets Oracle `DATE` values. |

> Rolling back SQLite restores only local progress. Separately verify any rows already written to the destination, partitions already replaced, and logs already purged. Follow the [rollback steps](deploy/UPGRADE.md) to confirm the recovery point before restarting.

</details>

<details>
<summary>Performance results and test conditions</summary>

Local runs with test data in isolated MySQL 8.4, Oracle Free, and Doris 4.1.3 environments verified timestamp-based incremental syncs, Oracle log-based incremental syncs, daily partition checks, and partition rebuilds. The throughput figures below cover only the MySQL-to-Doris path.

On 2026-12-13, the benchmark ran on a single host with isolated MySQL 8.4 and Doris 4.1.3 instances and one Doris replica. The full sync transferred 10 million rows with 3 columns using 4 readers and 2 writers. Each batch held up to 50,000 rows or 8 MiB. Writes used Zstd compression and connected directly to the BE. Timings cover the sync engine only and exclude data generation and result verification.

| Scenario | Elapsed time | Throughput | P95 PUT latency per batch | Peak working set |
| --- | ---: | ---: | ---: | ---: |
| Standard full sync, two runs | 12.24–12.95 s | 772,000–817,000 rows/s | 139–159 ms | 113.8–114.5 MiB |
| Additional 100 ms delay per batch on the write side | 20.90 s | 479,000 rows/s | 218 ms | 112.5 MiB |

A concurrent test initialized two tables with 100,000 rows each, then updated 5,000 rows per table in each round. The 600 rounds took about 9 minutes and finished with 0 unfinished batches and 0 pending items. The final source and destination hashes matched row by row for both tables. For production capacity planning, repeat the measurements with your actual row widths, network, concurrency, and replica count.

</details>

## License

LetheWake is licensed under the [Apache License 2.0](LICENSE) (`Apache-2.0`). Third-party dependencies and independently distributed plugins are subject to their own licenses.
