# 插件使用与运维

LetheWake 在没有插件目录的情况下，仍然可以使用现有的 Oracle、MySQL、Doris 和 SQLite。旧配置继续由原命令和表单管理。需要在工作区以外开发插件时，请先看 [SDK 教程](SDK.md)。希望试用新管道时，可以把[示例](../../samples/plugins/lethewake.v2.json)和配套的 [input](../../samples/plugins/input/) 复制到一个独立目录。

## 安装与检查

首版使用受信任的本地插件。一个包对应一个目录和一个独立的程序集加载上下文，宿主共享 Contracts 类型。不同插件可以使用不同版本的私有依赖。**插件与宿主在同一个进程中运行，具有宿主进程的权限。** 目录摘要用于核对部署内容，无法证明作者身份。请先审核来源，只允许部署账号替换包和启用清单。运行中的任务不能依赖强制卸载取消。

目录中应有 `enabled.json` 和 `<packageId>/<packageVersion>/`。版本目录包含 `plugin.json`、入口 DLL、`.deps.json` 和插件私有依赖，不能额外附带 `LetheWake.Contracts.dll`。未列入启用清单的目录不会被执行。先用 SDK 的 `validate` 和 `lock` 命令校验并生成清单，再将完整目录放到 CLI、Web 都能读取的位置。每个宿主在启动时加载自己的快照。

下面以 PowerShell 和已放入 PATH 的发布程序为例。从 SDK 教程的工作目录继续操作，`$plugins` 指向上一步生成的插件目录。

```powershell
$cfg = (Resolve-Path ./lethewake.v2.json).Path
lethewake plugins validate --plugins $plugins --json
lethewake plugins list --plugins $plugins
lethewake plugins describe example.orders.ndjson --plugins $plugins --json
lethewake check --config $cfg --plugins $plugins
lethewake preview --config $cfg --table orders --plugins $plugins --limit 5
lethewake sync-full --config $cfg --table orders --plugins $plugins
lethewake pending --config $cfg --all-mappings --plugins $plugins --json
```

`plugins validate` 检查实际启用的目录和工厂，异常时退出码为 2。它会载入受信任的代码，静态验包应使用 SDK 工具。`check` 会打开实际连接。`preview` 使用与传输相同的变换链和编码器，不推进进度。示例的账本位于配置目录下的 `output/orders_checked/ledger.json`，只适用于小规模样例。

从 Web 发布目录运行 `lethewake-web --config <配置绝对路径> --plugins <插件根目录绝对路径> --urls http://127.0.0.1:5080`，确保同目录的 `wwwroot` 与程序一起升级。未传 `--plugins` 时，宿主在自己的应用目录下找 `plugins`，显式传入相对插件路径也相对于应用目录。服务部署优先使用绝对路径。独立 Watchdog 不需要插件目录。

## 使用配置副本升级

1. 对照[旧进度升级与回退说明](../../deploy/UPGRADE.md)，先保留原程序、旧配置、状态库一致性备份和足够的源日志。确保各旧进程使用相同的工作目录和状态库。
2. 如果旧配置含有内联连接串、密码或告警地址，先改为 `*Env` 引用。V2 的插件选项只传入声明需要的环境变量名称。不要在命令参数、模板或日志中放入环境变量的值。
3. 在**旧服务原来的工作目录**中执行以下命令，先看迁移报告，再输出新文件。现有文件不会被覆盖。旧格式相对路径沿用原工作目录，迁移副本固定等价的绝对路径。自行编写 V2 时，状态库、日志、心跳、示例读写路径以配置文件所在目录为准。

```powershell
lethewake config migrate --config ./lethewake.json --dry-run --json
lethewake config migrate --config ./lethewake.json --output ./lethewake.v2.json --json
```

4. 核对报告里的 `compatible`、`mappingHash`、`targetKey`、`sourceKey`、已有进度和未结数量。只读检查使用 SQLite 的只读连接，不执行状态迁移或远程业务写入。迁移处理的是现有宿主认识的 V1 配置字段，不要用它重写其他系统自定义的扩展文件。
5. 先升级全部读写宿主和静态资源，再切换配置路径。新宿主同时支持 V1 与 V2。V1 继续按原格式保存。V2 通过独立接口编辑，使用 `--disable-v2-edit` 可关闭新版编辑。不要同时运行新旧两个写入版本。
6. 保持项目名、管道 ID、物理实例标识、表和投影稳定。改名保留 ID，改源、目标、关键列或变换规则会改变映射。清理旧待办后才能调整映射。新规则过滤掉之前已写入的数据时，单独执行全量覆盖不会删除旧行，需要切换空目标或按范围核验重建。

## 源、目标和变换

V2 使用 `Connections` 和 `Pipelines`。一个连接的名称可以由多条管道引用。外部连接需要明确 `InstanceId`，访问同一物理存储的别名要使用相同标识。`ProviderId` 由已启用的包声明。语义和选项版本默认都是 1。改变影响数据的实现时应升级语义版本。未知选项的原始 JSON 由配置编辑器保留，缺插件时相关资源只读。

外置插件的路径、物理库名、默认 schema 和其他资源标识必须显式填写。不要把它们藏在 `PathEnv` 或 `SchemaEnv` 之类的环境变量中。首版仅接受外置凭据引用 `PasswordEnv`、`TokenEnv`、`ApiKeyEnv`、`SecretEnv`、`CredentialEnv`。内置数据库继续支持原有连接串环境变量。如果新插件和内置 Doris 访问同一张表，请让外置 `InstanceId` 对应 Doris 的稳定集群标识，并在 `Options.Database` 中填写实际库名，让两个入口使用相同的物理目标锁。

官方内置 ID 为 `lethewake.oracle`、`lethewake.mysql` 和 `lethewake.doris`。旧字段经过转换后仍由同一批内置适配器执行。V2 支持多个源和外部目标，当前内置 Doris 连接限一个。宽表定义需要指定同一 Doris 连接，非 Doris 写入端不获得 Doris DDL、视图或脚本权限。

每条管道按顺序执行 `Transforms`。下面是操作示例，输入字段名和类型需要与实际源表对应。

```json
[
  { "ProviderId": "lethewake.rename", "Options": { "column": "STATUS", "to": "order_status" } },
  { "ProviderId": "lethewake.map", "Options": { "column": "order_status", "values": { "N": "new", "P": "paid" } } },
  { "ProviderId": "lethewake.convert", "Options": { "column": "QTY", "type": "Decimal", "precision": 18, "scale": 2 } },
  { "ProviderId": "lethewake.filter", "Options": { "column": "order_status", "equals": "paid" } }
]
```

- 变换保持列数不变，不能改写主键或分区键。执行前检查输出结构，预览、传输和补数使用同一条链。插件应是确定性的，不能依赖外部可变字典、当前时间和随机数。
- 对不可变追加源，过滤掉的行不会发送。对可修改源，增量记录不再符合条件时需要按原完整键发送删除，目标没有这种能力就拒绝组合。原始删除事件不经过过滤。过滤链与 Oracle 自动清理不能同时启用。
- 同一过滤规则对可修改的源重跑全量时，已退出筛选范围的键会生成删除操作。更换过滤规则后，如果本地状态库发现旧映射已经使用过同一目标，会返回 `filter_target_requires_rebuild`。请用空的新目标初始化，核实结果后切换。对于状态库中没有记录的目标，请在第一次写入前自行核对它为空。源端已完全消失的记录仍需要通过日志或分区替换处理。
- 报告保留读入和核实行数，另有 `rowsEmitted`、`rowsSkippedByTransform` 和 `rowsVerified`。源端明确结束后才能提交进度，目的端的拒收或过滤仍然是失败。空输入和全部过滤是两种不同的结果。
- 开启变换后的分区巡检会独立重读源端分区并计算转换后的指纹，请配置校验列并预留额外读取预算。首次使用先运行 `inspect --no-heal`，再决定是否允许按日替换。只支持全量的管道使用 `Strategy: full`，定时增量不处理这些管道。

## Web API

原有路由继续支持 V1。使用含外置提供方、变换等扩展语义的 V2 资源访问原有表、执行及任务接口时，请加 `X-LetheWake-Format: 2` 或 `Accept: application/vnd.lethewake.v2+json`。未声明版本的旧页面可能收到 `409 config_v2_required`，请部署匹配的静态资源。新接口由当前 Web 控制台自动使用。

| 路由 | 用途 |
| --- | --- |
| `GET /api/plugins` | 已装配的描述、目录与配置版本、启用问题和重启提示。 |
| `GET /api/plugins/{role}/{id}` | 指定源、目标或变换的能力、选项和双语字段信息。 |
| `POST /api/plans/validate` | 校验计划和操作能力，支持 `PipelineId` 与 `Changes` 草稿。静态检查不代替实际连通性和结构验证。 |
| `GET /api/v2/{resource}`、`GET /api/v2/{resource}/{key}` | 查询连接、管道及宽表。资源名分别为 `connections`、`pipelines`、`wide-tables`。 |
| `POST /api/v2/connections/{name}/check` | 测试一个连接。 |
| `POST /api/v2/{resource}`、`PUT /api/v2/{resource}/{key}`、`DELETE /api/v2/{resource}/{key}` | 创建、修改或删除。键分别取连接名、管道 ID 和宽表名。 |
| `GET /api/recovery/open` | 列出项目下所有映射的未结批次与操作，包括已不在当前配置中的记录。 |

修改资源时，用最新 `GET /api/plugins` 返回的版本设置 `If-Match: "<configVersion>"` 和 `X-Catalog-Version: <catalogVersion>`。缺少条件返回 428，版本冲突返回 409。重新读取并核对后再保存。省略属性表示保留原值。不要把脱敏后的配置直接覆盖到磁盘。

## 中断与回退

- `plugin_missing` 或 `plugin_contract_incompatible` 时保留原配置。核对加载路径、平台、版本和包摘要。不要让新实现沿用尚未完成的旧操作。启用清单变化需要重启，不能在线替换正在加载的目录。
- `recovery_binding_mismatch` 表示旧批次需要原版本包、编码、输出结构或分批设置。先通过 `pending --all-mappings --json` 查看原映射与标签，恢复完整环境后再执行原同步模式。未知回执或无法核实的数据保持暂停。
- 变更包之前停止接收新任务，确认待办、排空工作、备份原包与清单。用新目录替换启用清单后重启 CLI 和 Web，核对两边目录版本，再对单表试运行。若已有不明远程写入，应先对账，不能只替换本地 SQLite 就继续执行旧程序。
- BCL 的 `LetheWake.Pipelines` Meter 提供批次时延、转换跳过行数、失败次数、恢复检查时的未结数和待办年龄，以及估算的缓冲预算占用。只使用提供方和运行模式等低基数字段，不以业务行或标签作为指标维度。
