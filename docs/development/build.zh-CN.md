# 从源码构建和测试

[LetheWake](../../README.zh-CN.md) · [English](build.md)

想直接运行免安装示例，请看[安装与启动](../getting-started/installation.zh-CN.md)。

**只想看看页面，或者了解一次同步是怎么完成的，可以先不准备数据库。** 仓库里附带了工单表和库存流水表的配置示例，测试也会自行准备数据。先启动本地 Web 服务，再用浏览器访问它。直接打开 `wwwroot/index.html` 无法读取管道配置和同步记录。

**下载源码 → 安装 .NET SDK → 编译项目 → 启动控制台 → 查看示例管道。**

下面的步骤只用到 .NET SDK 和浏览器。Node.js 用于后面的前端测试。

示例配置默认使用中文。点击控制台右上角的 **EN** 可以切换到英文，也可以在本地配置副本中设置 `"Language": "en-US"`，将英文设为默认语言。

### Windows

1. **下载并解压源码。** 在仓库页面点击 **Code → Download ZIP**，把压缩包完整解压到本地。已经用 Git 克隆过的可以直接使用现有目录。
2. **安装 .NET 11 SDK。** 在 [.NET 下载页](https://dotnet.microsoft.com/download/dotnet/11.0)选择适合自己系统的 SDK，版本要求见 [global.json](../../global.json)。只安装运行时无法从源码编译项目。
3. **进入项目目录。** 打开能同时看到 `README.md`、`LetheWake.slnx`、`configs` 和 `src` 的文件夹，在地址栏输入 `powershell` 并回车。下文的命令都从这个目录开始运行。
4. **编译项目。** 依次运行下面两条命令。第一条会显示当前项目使用的 SDK 版本，第二条会还原依赖并编译。第一次还原依赖通常需要联网，等到显示编译成功、0 个错误后再继续。

   ```powershell
   dotnet --version
   dotnet build LetheWake.slnx -c Release
   ```

5. **准备一份自己的配置。** 在同一个窗口运行下面的命令。它会把[示例配置](../../configs/lethewake.sample.json)复制为 `configs/local.demo.json`。以后在页面上保存的修改会写进这份副本，已有的副本会保留。

   ```powershell
   if (-not (Test-Path -LiteralPath 'configs/local.demo.json')) {
       Copy-Item -LiteralPath 'configs/lethewake.sample.json' -Destination 'configs/local.demo.json'
   }
   ```

6. **启动网页。** 运行下面的命令。看到终端显示监听地址后，用浏览器打开 <http://127.0.0.1:5080/>。

   ```powershell
   dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
   ```

打开“同步管道”，第一次使用示例配置时，可以看到 `mes_work_order` 和 `wms_inventory_log` 两条管道。能看到这两个名称，说明网页已经可以读取本地配置。此时还没有执行同步，页面里没有历史记录，提示“未连接守护进程”也是正常的。

**使用网页时请保留启动它的终端窗口。** 在这个窗口按 `Ctrl+C` 可以停止服务。以后再打开时，进入同一个目录，运行第 6 步的命令即可。更新过源码后，先重新执行第 4 步。

### Linux

安装与 [global.json](../../global.json) 兼容的 .NET 11 SDK，在项目目录打开终端，依次运行下面的命令。

```bash
dotnet --version
dotnet build LetheWake.slnx -c Release
test -e configs/local.demo.json || cp configs/lethewake.sample.json configs/local.demo.json
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

在运行服务的电脑上访问 <http://127.0.0.1:5080/>。上面的地址只供本机访问。如果安装在另一台服务器上，请参考[部署说明](../operations/deployment.zh-CN.md)。

### 想先试一次同步

保持网页运行，另开一个终端进入项目目录。完成前面的编译后，Windows 和 Linux 都可以运行下面这条命令。

```bash
dotnet test tests/LetheWake.Tests -c Release --no-build --filter "FullyQualifiedName~RunTableSyncAsync_FullAndIncremental"
```

看到 **1 个测试通过**，就已经在本机跑完了一次全量和一次增量同步。这个[示例](../../tests/LetheWake.Tests/SyncEngineServiceTests.cs)里一开始有 5 行数据，每批最多写 2 行，所以分成了 3 批。全量结束后触发一次宽表刷新，再读入 2 行变化，最后保存的日志序号为 `99`。

这里使用项目中的同步引擎和临时 SQLite 数据库，源库和 Doris 的响应由测试程序模拟。**测试使用自己的状态库，运行结果不会出现在刚才打开的网页里。** 如果想看看页面如何显示分区差异和上下游关系，可以打开[视觉元素库](http://127.0.0.1:5080/visuals.html)，里面有单独准备的演示数据。

### 不熟悉命令行，也可以请 AI 协助

如果使用的编程助手可以读取本机文件并运行命令，可以在项目目录中把下面这段话发给它。先用示例配置打开网页即可，不需要把数据库密码交给助手。

```text
请帮我在这台电脑上运行 LetheWake，先用仓库里的示例配置了解项目。

请阅读 docs/development/build.zh-CN.md 和 global.json，检查当前目录和 .NET SDK 版本。
编译 LetheWake.slnx 的 Release 版本，用本地配置副本启动网页控制台。
如果已有个人配置，请保留原文件，另外创建一份演示配置。
请确认网页能列出工单和库存两条示例管道，再运行本指南中的全量和增量同步测试。
这次不连接业务库，也不执行真实写入。请告诉我访问地址、测试结果，以及怎样停止和重新启动服务。
```

### 如何运行测试

前面的同步示例只运行了一个测试。需要检查整个项目时，在源码目录中运行下面两条命令。部分 .NET 测试会在本机临时启动 HTTP 服务。网页测试需要 Node.js，直接运行即可，不需要安装 npm 包。

```bash
dotnet test LetheWake.slnx -c Release
node --test tests/web-console.test.mjs
```

如果想了解程序在写入后突然退出会怎么样，可以看[进程恢复测试](../../tests/LetheWake.Tests/ProcessRecoveryTests.cs)。测试会在指定步骤结束专门启动的子进程，再用同一份 SQLite 状态库重新启动。远端写入和刷新结果由测试程序模拟。

## 本地集成测试环境

仓库提供了[本地 Docker Compose 配置](../../deploy/docker-compose.synthetic.yml)。它只启动两个数据库服务。试跑真实同步还需建表、准备样本数据并调整连接地址。默认映射端口为 MySQL `13306`、Doris FE HTTP `18030`、BE HTTP `18040` 和查询端口 `19030`。

```bash
docker compose -f deploy/docker-compose.synthetic.yml up -d
```

[故障排查](../operations/troubleshooting.zh-CN.md)
