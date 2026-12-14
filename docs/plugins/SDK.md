# LetheWake 插件 SDK

使用 .NET 11 SDK 和本地 NuGet 包即可在仓库外开发插件。下面的验收只读写本地样例文件，使用 SQLite 保存同步进度，不要求安装 Oracle、MySQL、Doris 或 JVM。

| 包 | 使用者 | 内容 |
| --- | --- | --- |
| `LetheWake.Contracts` | 宿主与插件 | `LetheWake.Contracts.Plugins.V1` 契约及共享 DTO |
| `LetheWake.Sdk` | 插件工程 | 传递引用 Contracts，提供发布目标、离线清单检查和锁文件命令 |
| `LetheWake.Sdk.Testing` | 测试工程 | 按声明能力执行合约测试，检查读取、转换、丢失写入响应后的查证 |
| `LetheWake.Templates` | `dotnet new` | 三种插件模板，以及含 V2 配置、输入和合约客户端的 `lethewake-demo` 模板 |

## 1. 准备本地包源

维护者在仓库根目录使用 PowerShell 7。SDK 和样例均按 1.0.0 固定版本发布。每次验证使用全新的工作目录，避免同版本旧缓存干扰结果。

```powershell
$repo = (Get-Location).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("lethewake-sdk-" + [guid]::NewGuid().ToString('N'))
$feed = Join-Path $work 'feed'
$null = New-Item -ItemType Directory -Path $feed
foreach ($project in 'src/LetheWake.Contracts','sdk/LetheWake.Sdk','sdk/LetheWake.Sdk.Testing','sdk/LetheWake.Templates') {
    dotnet pack $project -c Release -o $feed --source $feed -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw "Pack failed $project" }
}
```

外部开发者只需拿到这四个 NuGet 包及发布后的宿主。将 `$work` 设为一个新工作目录的绝对路径，`$feed` 设为存放四个包的目录。以下命令不引用仓库项目。示例仅使用本地包源，联网依赖检查需在发布前另外完成。

## 2. 生成、测试和发布

```powershell
Set-Location $work
$env:DOTNET_NEW_HOME = Join-Path $work 'template-hive'
$env:NUGET_PACKAGES = Join-Path $work 'packages'
$plugins = Join-Path $work 'plugins'
dotnet new install "$feed/LetheWake.Templates.1.0.0.nupkg"
dotnet new lethewake-source    -n Example.Orders -o Example.Orders --no-update-check
dotnet new lethewake-transform -n Example.Status -o Example.Status --no-update-check
dotnet new lethewake-sink      -n Example.Audit  -o Example.Audit  --no-update-check
dotnet new lethewake-demo -o . --no-update-check

dotnet build Conformance -c Release --source $feed -p:NuGetAudit=false
dotnet Conformance/bin/Release/net11.0/Conformance.dll

foreach ($name in 'Example.Orders','Example.Status','Example.Audit') {
    $target = Join-Path $plugins ($name.ToLowerInvariant() + '/1.0.0')
    dotnet publish $name -c Release --source $feed -p:NuGetAudit=false -o $target
    if ($LASTEXITCODE) { throw "Publish failed $name" }
}
$tool = Join-Path $env:NUGET_PACKAGES 'lethewake.sdk/1.0.0/tools/net11.0/LetheWake.Sdk.dll'
dotnet $tool validate "$plugins/example.orders/1.0.0"
dotnet $tool lock $plugins example.orders/1.0.0 example.status/1.0.0 example.audit/1.0.0
```

`Conformance` 只用于测试。测试包对每项声明能力要求配套用例，缺少用例会返回 `Failed`，未声明能力显示 `NotDeclared`。丢响应测试会真实写入调用方提供的测试目标，丢弃初次响应后打开新会话按原标签查询。只传入隔离测试目录。

`dotnet publish` 会检查 `plugin.json`、入口 DLL、同名 `.deps.json` 及共享契约是否重复。发布时使用干净的新目录，保留所有私有 DLL 与平台资源。即使只改一个文件，也要重新生成包摘要。命令 `lock` 会重新生成整份启用清单，参数必须列出所有要启用的包，只能用于已核对来源的版本。生产环境先生成候选清单，经部署方审阅后停写切换。

## 3. 运行五行全量和两行增量

将 `$cli` 设为已发布的 CLI 可执行文件绝对路径。Web 使用相同的 `--plugins` 与配置文件。从 Web 的插件目录和 CLI 的 `plugins list --json` 对照提供方和目录版本。CLI 列出插件时无需配置文件。

```powershell
$cfg = Join-Path $work 'lethewake.v2.json'
& $cli plugins validate --plugins $plugins --json
& $cli plugins describe example.orders.ndjson --plugins $plugins
& $cli check --config $cfg --plugins $plugins
& $cli preview --config $cfg --plugins $plugins --table orders --limit 2
& $cli sync-full --config $cfg --plugins $plugins --table orders

# 在全新示例中只追加一次。
$inputFile = Join-Path $work 'input/orders.ndjson'
$tail = Get-Content -LiteralPath "$work/input/append.ndjson" -Raw
$first = (Get-Content -LiteralPath $inputFile -Raw).TrimEnd()
[IO.File]::WriteAllText($inputFile, $first + [Environment]::NewLine + $tail)
& $cli sync-inc --config $cfg --plugins $plugins --table orders
& $cli sync-inc --config $cfg --plugins $plugins --table orders
& $cli pending --config $cfg --plugins $plugins --all-mappings --json

$ledger = Get-Content -LiteralPath "$work/output/orders_checked/ledger.json" -Raw | ConvertFrom-Json -AsHashtable
$ledger.Rows.Count
$ledger.Batches.Count
```

预期全量 5 行、增量 2 行、再执行增量 0 行。默认分批配置下，账本有 7 个唯一订单和 2 条批次凭据。状态 N、P、S 分别映射为 new、paid、shipped。预览不写入目标。没有遗留操作时，最后的 `pending` 输出空数组。

## 4. 自定义插件

每个提供方使用独立、固定的小写 ID。更换命名空间或入口类时，同时修改 `plugin.json` 的 `entryAssembly` 和 `entryType`。部署目录为 `<root>/<packageId>/<packageVersion>/`。插件目录由绝对路径或相对于宿主部署目录的路径确定，默认是宿主旁的 `plugins`。V2 业务数据路径按配置文件所在目录解析。

```json
{
  "manifestVersion": 1,
  "packageId": "example.orders",
  "packageVersion": "1.0.0",
  "contractMajor": 1,
  "minContractMinor": 0,
  "entryAssembly": "Example.Orders.dll",
  "entryType": "Example.Orders.PluginFactory",
  "exports": [
    {
      "role": "source",
      "id": "example.orders.ndjson",
      "semanticVersion": 1,
      "optionsVersion": 1,
      "capabilities": ["describe", "preview", "full", "orderedSequence", "appendOnly"]
    }
  ]
}
```

- 工厂实现 `IPluginFactory`，提供公开无参构造。工厂和描述读取阶段不得访问业务系统，具体连接由会话按需打开。清单 `exports` 必须与工厂的提供方 ID、角色、语义版本、选项版本和能力集合完全一致。同一角色同一 ID 发生冲突时，不按加载顺序挑选胜者。内置命名空间 `lethewake.` 保留。
- 源实现 `ISourceConnector` 和 `ISourceSession`。样例只接受从 1 开始连续递增的不可变订单，每行一个 UTF-8 JSON 对象。位置令牌含版本、末行编号和输入前缀摘要。按 `(After, Through]` 读取，最后发送恰好一次 `SourceItem(null, true)`。截断、跳号、前缀变化和读取失败均不得推进进度。
- 目标实现 `ISinkConnector` 和 `IWriteSession`。编码器交出批次后，不再修改已交出的内存。按原标签、表名、摘要、预期行数验证回执，未见过的标签返回 `Pending`。样例按订单号拒绝同键异值，数据和回执作为一个文件原子替换。整本账会重读和重写，仅适用于小规模合约验证。样例没有变更覆盖、删除、DDL、修复及视图能力。
- 变换实现 `ITransformConnector` 和 `ITransform`。先编译输出结构，再对每条输入独立执行。归还新数组，禁止修改输入、主键或分区值。过滤必须声明 `filter`，变换失败必须抛出异常。更改影响数据的选项、映射表或变换规则时更新语义版本。
- 配置字段使用 `PluginField` 描述，提供中文和英文标签。宿主只向插件传递当前连接选项。凭据用环境变量名引用，错误只返回诊断码，不回显连接串、路径内容或业务行。
- 扩展分片能力时声明 `splits` 并实现 `ISplitSourceSession`，同一读取上界下的分片 ID 必须稳定。分区源需要 `IPartitionSourceConnector` 和 `IPartitionSource`，可巡检目标需要 `IInspectableSinkConnector` 和 `IPartitionInspector`。原子修复额外要求 `IRepairableSinkConnector` 和 `IAtomicPartitionRepair`。先验证独立指纹、临时分区和响应丢失恢复，再声明对应能力。
- SDK 模板不依赖数据库驱动。仓内新增 SQL 方言仍须通过 Core 的类型化翻译器和架构测试。外部包另行审查，不向前端下发插件脚本。

### 自定义有序增量策略

源可以额外声明 `strategy.<小写ID>`，例如 `strategy.wap`。在 `plugin.json` 的 `capabilities`、工厂描述和 V2 管道的 `Strategy` 中使用同一个完整名称。在 `ReadAsync` 中读取 `SourceRange.Strategy`，其值为完整的 `strategy.wap`。插件应拒绝未实现的策略。自定义策略和 `orderedSequence` 遵守同一读取保证，包括稳定上界、可重复读取、空区间结束标记、取消和源位置保护。声明策略不会自动获得删除、分区或源端清理能力。

在测试项目中用 `PluginConformance.AddOrderedReadChecks` 注册所有有序策略。回调按完整名称提供一组已知位置和预期行。以下示例中的 `checks` 是传给 `PluginConformance.RunAsync` 的测试字典。

```csharp
PluginConformance.AddOrderedReadChecks(checks, source, session, table, strategy => strategy switch
{
    "orderedSequence" => (null, end, expectedRows),
    "strategy.wap" => (wapStart, wapEnd, wapRows),
    _ => throw new InvalidOperationException("fixture_missing")
});
```

每种策略独立报告结果。套件对同一区间核对两次行顺序与内容，再读一次空区间，三次都检查结束标记。随包的订单示例只声明 `orderedSequence`。

## 5. 版本与故障恢复

`enabled.json` 中每项包含 `packageId`、`packageVersion` 和 `sha256`，位于根对象的 `packages` 数组内。摘要算法按序号比较排序全部文件的相对路径，分隔符统一为 `/`。每项写入 UTF-8 文件名、零字节、32 字节原始文件摘要，然后对拼接结果求 SHA-256。锁文件位于包目录外。校验摘要只能证明与部署方锁定的内容一致，不能替代来源审查。运行期间禁止原地修改版本目录。

| 诊断 | 核查动作 |
| --- | --- |
| `plugin_missing`、`plugin_dependency_missing` | 核对目录、精确版本、入口与依赖，重新发布到空目录，勿从别的插件复制 DLL。 |
| `plugin_contract_duplicate`、`plugin_contract_incompatible` | 共享宿主的 Contracts。检查主版本与最低次版本，移除手工引入的重复契约。 |
| `plugin_id_conflict`、`plugin_manifest_mismatch` | 对照清单与实际工厂，检查保留 ID、角色和能力。 |
| `plugin_digest_mismatch`、`plugin_invalid_path` | 停用受影响包并核对来源。检查目录链接、包内容与清单，禁止自动重签。 |
| `recovery_binding_mismatch` | 恢复原二进制、原配置、原锁清单和原分批参数，处理完原批次再升级。 |

外置插件与宿主同进程，加载上下文只用于隔离依赖版本。仅安装受信任的本地插件。切换前停止新写入，核对未结批次和待办，保存一致的状态库副本、配置及原包。重启 CLI 守护进程和 Web 后检查目录版本。回退前核实业务数据与源端回放范围，单独恢复 SQLite 无法撤销远端写入。

## 6. 仓库内复跑

```powershell
dotnet test tests/LetheWake.Tests -c Release --filter "FullyQualifiedName~PluginPackageTests|FullyQualifiedName~ExternalSdkConsumerTests"
pwsh -File tests/Release/Verify-Plugins.ps1
```

插件单测使用本地包源、临时模板目录和进程内文件样例。发布矩阵另需 Windows x64、.NET 11 的离线还原缓存、Docker 和已缓存的 Linux 镜像（默认 `postgres:18`）。镜像覆盖入口为 Bash，禁用容器网络且不启动数据库。每次在 `artifacts/plugin-migration/release/<RunId>/` 保存独立结果。矩阵还将两种不同版本的私有托管依赖和独立命名的 Linux 原生库装入测试插件。原生库取自缓存的 SQLitePCLRaw 2.1.11，测试只读其版本号。

需要将构建和容器权限分开时，可先用 `-RunId <唯一名称> -BuildOnly` 构建，在同一工作树中用相同名称和 `-ContainerOnly` 运行容器。后者不重新编译。查看 `matrix.json` 中各组依赖和主程序哈希，再对照 `verified.json` 中空目录、启用及移除插件三个阶段的实际目录、版本和账本结果。
