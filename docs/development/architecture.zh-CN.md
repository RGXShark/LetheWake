# 同步机制与代码导读

[LetheWake](../../README.zh-CN.md) · [English](architecture.md)

## 同步过程中会发生什么

下面是当前版本的数据流。业务数据写入 Doris，SQLite 单独记录每批数据处理到了哪里。

```mermaid
flowchart LR
    O[Oracle] --> L[LetheWake]
    M[MySQL] --> L
    L -->|Stream Load| D[Doris 基表]
    D --> V[物化视图与宽表]
    L <-->|批次与进度| S[(SQLite)]
```

一张表可以分成很多批写入。假设前面几批都写完了，最后一批发送后网络断开，这时程序还不知道 Doris 有没有收到最后一批。每批发送前，LetheWake 都会记录这批数据的标签、范围、行数和摘要。下次运行时，程序会按原来的标签查询结果。即使 Doris 已经返回 `VISIBLE`，如果还核实不了写入行数，程序也会保留原来的同步进度。

所有批次都已可见、行数吻合且没有过滤行后，程序会把新的同步进度、源端确认和下游刷新待办一起写入本机的 SQLite。假如这时程序退出了，下次启动同步时还会继续处理未完成的操作。多步 SQL 脚本执行到一半时，已经执行过的部分可能会产生重复结果，这种情况需要人工核实。

修复分区时，程序先把当天的数据写进临时分区，核对临时分区和源端数据，确认一致后再替换正式分区。替换完成后还会重新检查正式分区。页面会保留修复前的差异，方便对照复核结果。

## 仓库里包含什么

| 内容 | 用途 |
| --- | --- |
| [命令行和守护进程](../../src/LetheWake.Host.Cli/) | 单次执行同步、预览、巡检，也可以定时运行 |
| [网页控制台](../../src/LetheWake.Host.Web/) | 在浏览器中管理管道、查看差异和执行任务，前端使用原生 JavaScript 模块 |
| [独立监控程序](../../src/LetheWake.Host.Watchdog/) | 读取心跳和任务进展，在主进程退出或长时间没有进展时告警 |
| [数据结构和接口](../../src/LetheWake.Contracts/) | 定义源表、读取范围、同步进度、批次回执和恢复记录 |
| [同步引擎](../../src/LetheWake.Core/) | 负责分片读写、对账、恢复和下游联动 |
| [数据库适配器](../../src/Adapters/) | 连接 Oracle、MySQL、Doris 和本机 SQLite |
| [插件宿主](../../src/LetheWake.PluginHost/) · [SDK](../../sdk/) | 加载已启用的包、隔离依赖，提供开发模板和合约测试 |
| [测试代码](../../tests/LetheWake.Tests/) | 包含模拟源库、Doris 回执、分区修复和[进程重启测试](../../tests/LetheWake.RecoveryProbe/) |

## 想了解实现，可以从哪里开始

如果想看一次全量同步怎样接到增量同步，可以打开 [SyncEngineServiceTests.cs](../../tests/LetheWake.Tests/SyncEngineServiceTests.cs) 中第一个测试，在 [RunTableSyncAsync](../../src/LetheWake.Core/SyncEngineService.cs) 打一个断点。前面运行的 5 行工单示例就是这个测试。代码中经常出现的 `watermark` 指上一次已经确认的同步位置，可以是时间，也可以是日志序号。

如果主要想修改页面，从 [index.html](../../src/LetheWake.Host.Web/wwwroot/index.html) 和 [app.js](../../src/LetheWake.Host.Web/wwwroot/app.js) 开始看。比如同一天两边行数相同，为什么总览仍然提示有差异，可以对照 [model.js](../../src/LetheWake.Host.Web/wwwroot/model.js) 和[前端测试](../../tests/web-console.test.mjs)。中英文文案在 [Localization](../../src/LetheWake.Core/Localization/) 中统一维护。

如果想接入新的源库，可以先看 [`ISourceAdapter`](../../src/LetheWake.Contracts/Interfaces.cs) 和 [MySQL 的实现](../../src/Adapters/LetheWake.Sources.MySql/MySqlSourceAdapter.cs)。数据库驱动和连接逻辑放在适配器里。同步引擎只依赖 Contracts，通过 `SplitSpec` 描述要读取的范围，具体 SQL 由 [Translation](../../src/LetheWake.Core/Translation/) 中的方言生成器输出。依赖关系和 SQL 的范围有专门的[架构测试](../../tests/LetheWake.Tests/ArchitectureTests.cs)。

开发外置组件时，从[共享接口](../../src/LetheWake.Contracts/Plugins/V1/PluginContracts.cs)和[可选能力](../../src/LetheWake.Contracts/Plugins/V1/OptionalCapabilities.cs)开始。写入端通过 `ISinkConnector` 提供批次编码、写入和原标签查证。已有的 [`IDorisSink`](../../src/LetheWake.Contracts/Interfaces.cs) 仍可注入。一个目标能接收数据，并不意味着它支持原子替换分区或刷新物化视图。网页和命令行会按实际能力判断哪些操作可用。

<details>
<summary>举个例子，工单数量和产量都一样，程序怎么发现状态变了？</summary>

假设源端与 Doris 各有 100 张工单，总产量都是 500，但包含工单状态的哈希不同。把下面的方法加入 [`PartitionDifferTests`](../../tests/LetheWake.Tests/PartitionDifferTests.cs) 类，就可以试试这种情况。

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

加上这个用例后，预期有 **2 个测试通过**。`101` 和 `102` 代表两边已经算好的哈希。把两者改成相同的值再运行，`Assert.Single` 就会失败，因为没有检测到差异。恢复原值后测试会再次通过。

想追到哈希的来源，可以从[示例配置](../../configs/lethewake.sample.json)中的 `ChecksumColumns` 读到[分区指纹 SQL 生成器](../../src/LetheWake.Core/Translation/FingerprintSqlWriter.cs)。

</details>

<details>
<summary>按功能查找对应的实现和测试</summary>

| 想了解什么 | 实现 | 配套测试 |
| --- | --- | --- |
| 换了目标表，为什么要重新初始化？ | [管道身份与映射](../../src/LetheWake.Core/Planning/TablePlan.cs) | [PipelineStateTests](../../tests/LetheWake.Tests/PipelineStateTests.cs) |
| 一批写完，另一批还在执行，会发生什么？ | [批次传输与确认](../../src/LetheWake.Core/Pipeline/TransferPipeline.cs) | [BatchSafetyTests](../../tests/LetheWake.Tests/BatchSafetyTests.cs) |
| 怎样发现工单状态悄悄变了？ | [分区差异判断](../../src/LetheWake.Core/PartitionDiffer.cs) | [PartitionDifferTests](../../tests/LetheWake.Tests/PartitionDifferTests.cs) |
| 替换分区时断线了，如何恢复？ | [分区修复](../../src/LetheWake.Core/Reconciliation/PartitionRepair.cs) | [PartitionRecoveryTests](../../tests/LetheWake.Tests/PartitionRecoveryTests.cs) |
| 基表已写入，刷新视图前进程退出了怎么办？ | [持久化待办与补偿](../../src/LetheWake.Core/Recovery/DownstreamWork.cs) | [ProcessRecoveryTests](../../tests/LetheWake.Tests/ProcessRecoveryTests.cs) |
| 在哪里修改控制台的差异展示？ | [前端状态判断](../../src/LetheWake.Host.Web/wwwroot/model.js) · [总览](../../src/LetheWake.Host.Web/wwwroot/overview.js) | [Web 控制台测试](../../tests/web-console.test.mjs) |

</details>

[从源码运行](build.zh-CN.md) · [性能与测试条件](../reference/benchmarks.zh-CN.md)
