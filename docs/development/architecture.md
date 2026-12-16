# How LetheWake works

[LetheWake](../../README.md) · [简体中文](architecture.zh-CN.md)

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
| [CLI and daemon](../../src/LetheWake.Host.Cli/) | Run one-off syncs, previews, and partition checks, or schedule recurring jobs |
| [Web console](../../src/LetheWake.Host.Web/) | Manage pipelines, review differences, and run tasks in a browser. The frontend uses native JavaScript modules |
| [Standalone watchdog](../../src/LetheWake.Host.Watchdog/) | Monitor heartbeats and task progress. Send alerts if the main process exits or stops making progress for too long |
| [Data structures and interfaces](../../src/LetheWake.Contracts/) | Define source tables, read ranges, sync positions, batch receipts, and recovery records |
| [Sync engine](../../src/LetheWake.Core/) | Read and write data in chunks, reconcile partitions, recover interrupted syncs, and trigger downstream operations |
| [Database adapters](../../src/Adapters/) | Connect to Oracle, MySQL, Doris, and local SQLite |
| [Plugin host](../../src/LetheWake.PluginHost/) · [SDK](../../sdk/) | Load enabled packages, isolate dependencies, and provide development templates and contract tests |
| [Tests](../../tests/LetheWake.Tests/) | Cover simulated source databases, Doris load responses, partition rebuilds, and [process restarts](../../tests/LetheWake.RecoveryProbe/) |

## Where to start reading the code

To see how a full sync leads into an incremental sync, open the first test in [SyncEngineServiceTests.cs](../../tests/LetheWake.Tests/SyncEngineServiceTests.cs) and set a breakpoint in [RunTableSyncAsync](../../src/LetheWake.Core/SyncEngineService.cs). This is the 5-row work order example you ran earlier. The `watermark` you'll see throughout the code is the last confirmed sync position. It can be a timestamp or a log sequence number.

To work on the Web console, start with [index.html](../../src/LetheWake.Host.Web/wwwroot/index.html) and [app.js](../../src/LetheWake.Host.Web/wwwroot/app.js). For example, why might **Overview** flag a mismatch when both sides have the same row count for a day? Compare [model.js](../../src/LetheWake.Host.Web/wwwroot/model.js) with the [frontend tests](../../tests/web-console.test.mjs). Both English and Chinese strings live in [Localization](../../src/LetheWake.Core/Localization/).

To add a source database, start with [`ISourceAdapter`](../../src/LetheWake.Contracts/Interfaces.cs) and the [MySQL implementation](../../src/Adapters/LetheWake.Sources.MySql/MySqlSourceAdapter.cs). Keep database drivers and connection logic in the adapter. The sync engine depends only on Contracts and uses `SplitSpec` to describe the range to read. Dialect-specific writers in [Translation](../../src/LetheWake.Core/Translation/) generate the SQL. [Architecture tests](../../tests/LetheWake.Tests/ArchitectureTests.cs) enforce the dependency rules and restrict where SQL can appear.

To develop a plugin, start with the [shared interfaces](../../src/LetheWake.Contracts/Plugins/V1/PluginContracts.cs) and [optional capabilities](../../src/LetheWake.Contracts/Plugins/V1/OptionalCapabilities.cs). A sink exposes a write session through `ISinkConnector`. The session encodes and writes batches and verifies each write using the original batch label. You can still inject the existing [`IDorisSink`](../../src/LetheWake.Contracts/Interfaces.cs). A sink that accepts writes may lack support for atomic partition replacement or materialized view refreshes. The Web console and CLI use each sink's capabilities to determine which operations are available.

<details>
<summary>How can LetheWake detect a status change when the work order count and total output match?</summary>

Suppose the source and Doris each have 100 work orders with a total output of 500, but their hashes differ because the hash includes the work order status. To try this case, add the following method to the [`PartitionDifferTests`](../../tests/LetheWake.Tests/PartitionDifferTests.cs) class.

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

To trace how LetheWake computes the hash, follow `ChecksumColumns` from the [sample configuration](../../configs/lethewake.sample.json) to the [partition fingerprint SQL writer](../../src/LetheWake.Core/Translation/FingerprintSqlWriter.cs).

</details>

<details>
<summary>Find the implementation and tests for a feature</summary>

| Question | Implementation | Tests |
| --- | --- | --- |
| Why do I need to reinitialize after changing the destination table? | [Pipeline identity and mapping](../../src/LetheWake.Core/Planning/TablePlan.cs) | [PipelineStateTests](../../tests/LetheWake.Tests/PipelineStateTests.cs) |
| What happens if one batch finishes while another is still running? | [Batch transfer and confirmation](../../src/LetheWake.Core/Pipeline/TransferPipeline.cs) | [BatchSafetyTests](../../tests/LetheWake.Tests/BatchSafetyTests.cs) |
| How does LetheWake detect a work order status change that a sync missed? | [Partition comparison](../../src/LetheWake.Core/PartitionDiffer.cs) | [PartitionDifferTests](../../tests/LetheWake.Tests/PartitionDifferTests.cs) |
| How does recovery work if the connection drops during partition replacement? | [Partition rebuilds](../../src/LetheWake.Core/Reconciliation/PartitionRepair.cs) | [PartitionRecoveryTests](../../tests/LetheWake.Tests/PartitionRecoveryTests.cs) |
| What if the process exits after writing to the base table but before refreshing the view? | [Saving and resuming downstream tasks](../../src/LetheWake.Core/Recovery/DownstreamWork.cs) | [ProcessRecoveryTests](../../tests/LetheWake.Tests/ProcessRecoveryTests.cs) |
| Where can I change how the console displays mismatches? | [Frontend state logic](../../src/LetheWake.Host.Web/wwwroot/model.js) · [Overview](../../src/LetheWake.Host.Web/wwwroot/overview.js) | [Web console tests](../../tests/web-console.test.mjs) |

</details>

[Build from source](build.md) · [Benchmarks](../reference/benchmarks.md)
