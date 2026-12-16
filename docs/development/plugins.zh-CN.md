# 开发插件

[LetheWake](../../README.zh-CN.md) · [English](plugins.md)

假设你想接入一种新的数据源，或者在写入以前，把不同业务系统里的状态码统一成同一种写法。源端读取、逐行转换和目标写入可以分开实现。现有的 Oracle、MySQL 和 Doris 连接器跟随宿主一起发布，**原来的配置可以继续用，首次启动也不需要准备插件目录。**

## 直接安装发行版 SDK

安装 .NET 11 SDK，下载 [LetheWake-plugin-sdk.zip](https://github.com/RGXShark/LetheWake/releases/latest/download/LetheWake-plugin-sdk.zip)，在下载目录打开 PowerShell。每个版本使用独立的工作目录。压缩包包含契约、SDK、测试工具和项目模板。

```powershell
$work = Join-Path $PWD ('lethewake-dev-' + [guid]::NewGuid().ToString('N'))
$feed = Join-Path $work 'feed'
Expand-Archive -LiteralPath ./LetheWake-plugin-sdk.zip -DestinationPath $feed
Set-Location $work
$templates = Get-ChildItem -LiteralPath $feed -Filter 'LetheWake.Templates.*.nupkg'
dotnet new install $templates.FullName
dotnet new lethewake-source -n Example.Orders -o Example.Orders --no-update-check
dotnet build ./Example.Orders -c Release --source $feed
```

完整演示请保留 `$work` 和 `$feed`，参考 [SDK 手册](../plugins/SDK.md) 第 2 节，先设置环境变量和 `$plugins`，跳过已完成的模板安装和源项目创建。从源码打包时再看第 1 节。另见[示例配置](../../samples/plugins/lethewake.v2.json)。

| 模板 | 示例 | 可以观察到什么 |
| --- | --- | --- |
| `lethewake-source` | [订单文件源](../../samples/plugins/Example.Orders/) | 从 NDJSON 逐行读取订单，记住已经处理的文件范围。 |
| `lethewake-transform` | [状态码转换](../../samples/plugins/Example.Status/) | 将 `N`、`P`、`S` 分别转换成 `new`、`paid`、`shipped`。 |
| `lethewake-sink` | [本地账本](../../samples/plugins/Example.Audit/) | 按订单号保存结果，遇到中断时可以查询原批次的写入凭据。 |

第一次全量同步写入 5 张订单。追加另外 2 张后，执行一次增量同步，账本里应该有 7 张订单。再执行一次，没有新数据，账本仍然只有 7 张。你也可以在网页里配置这条管道，先预览转换结果，再执行同步。

**插件需要由部署方明确启用。** 将包的版本和摘要写入启用清单，重启宿主后生效。插件与宿主共用进程，请只加载受信任的本地包。旧配置迁移、操作命令、兼容范围和回退步骤见[插件使用与运维](../plugins/OPERATIONS.md)。
