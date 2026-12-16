# Explore the Web console

[LetheWake](../../README.md) · [简体中文](console.zh-CN.md)

The screenshots show the English interface with sample data. Click any image to open it at full size.

| Pipelines | Partition checks |
| :---: | :---: |
| [![Six Oracle and MySQL pipelines with rows written, run status, and partition checks](../screenshots/en/pipelines.jpg)](../screenshots/en/pipelines.jpg) | [![Work order checks showing a 47-row discrepancy on December 11 and a December 10 repair awaiting verification](../screenshots/en/inspections.jpg)](../screenshots/en/inspections.jpg) |

| Wide tables | SVG library |
| :---: | :---: |
| [![A wide table with two upstream tables, their check results, and sample rows](../screenshots/en/wide-table.jpg)](../screenshots/en/wide-table.jpg) | [![Console wordmark and icons for tasks, partitions, and data sync](../screenshots/en/visuals.jpg)](../screenshots/en/visuals.jpg) |

1. In **Overview**, select a table to see its source, Doris destination, and downstream wide tables. Choose a date to inspect row counts and checksums.
2. In **Pipelines**, add or edit a pipeline, inspect the source schema, preview rows, and review the suggested Doris DDL.
3. Run a full sync, an incremental sync, or **Check only**. If the check finds a discrepancy, confirm the destination table and date before rebuilding that day's partition.
4. In **Wide tables**, review upstream tables and SQL, deploy or refresh materialized views, or run configured Doris scripts.
5. Open **Tasks**, **Logs**, or **Config** in the top right to track progress, cancel a job, or check which configuration version the daemon is using.
6. Open the [SVG library](http://127.0.0.1:5080/visuals.html) from the footer to browse and download icons by purpose. See [symbols.svg](../../src/LetheWake.Host.Web/wwwroot/symbols.svg), [visuals.js](../../src/LetheWake.Host.Web/wwwroot/visuals.js), and [visuals.css](../../src/LetheWake.Host.Web/wwwroot/visuals.css) for the icons, data flow diagrams, and partition views.

The console supports English and Chinese, light and dark themes, and serves its assets locally. **You can browse the overview and pipeline list without connecting to your databases.** Testing connections, reading schemas and samples, previewing wide tables, and running syncs all access the relevant databases.
