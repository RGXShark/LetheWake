# 兼容性回归

从仓库根目录执行。默认离线单元测试使用 `dotnet test LetheWake.slnx -c Release`，不需要旧版二进制或业务数据库。下面的对照脚本额外需要一份冻结版副本，专门检查源码测试不容易发现的兼容问题。

1. 在升级前完整保留原有工作区，包含未跟踪的源文件、配置示例与静态资源。编译原解决方案的 Release 版本。
2. 在 `artifacts/plugin-migration/baseline` 中建立 `Cli`、`Web`、`Watchdog` 和 `Tests`，分别复制对应程序及测试项目的 `bin/Release/net11.0` 全部内容，包括原生运行库。把旧版 `src/LetheWake.Host.Web/wwwroot` 原样复制到 `Web/wwwroot`。不要将生产数据库或凭据复制到夹具中。
3. 在当前版本执行以下命令。旧版消费程序以冻结的程序集编译，再分别装配两代依赖。结果在 `artifacts/plugin-migration/compat/latest.json`。

```powershell
dotnet build LetheWake.slnx -c Release
pwsh -File tests/Compatibility/Run-Compatibility.ps1
```

## 浏览器兼容矩阵

准备安装了 Chromium 的 Playwright 环境。若当前项目不能直接解析 Playwright，设置 `PLAYWRIGHT_MODULE` 指向现有模块。通过 [SDK 教程](../../docs/plugins/SDK.md)准备外置三个包和 `enabled.json`。脚本会复制样例插件到独立目录，不改传入的原件。

```powershell
node tests/Compatibility/web-matrix.cjs artifacts/plugin-migration/baseline artifacts/plugin-migration/compat "/absolute/path/to/plugins"
```

不传最后一个参数时，只跑四组旧新 UI/API 组合。传入后加测空白 V2 管道创建、CLI/Web 共用进度、旧页面拒绝特殊 V2 数据、插件缺失与启用清单变化。脚本会构造自己的临时配置，并使用随机回环地址。查看 `web-latest.json` 中的 `work` 获取每轮截图目录。

新版 UI 配新版 API 时还会检查搜索、按源筛选、任务取消、人工核实对话框和 SVG 图鉴筛选。任务与人工核实对话框使用受控的浏览器响应，不触发业务操作。后台取消、状态库保护和人工核实的实际效果分别由 `WebCapabilityApiTests`、`HostManualReviewTests` 和旧程序兼容脚本验证。

## README 截图夹具

先按[本地启动步骤](../../README.md)打开独立 Web 服务。另开一个终端运行下面的命令，使用它打印的新回环地址访问演示页面。

```bash
node tests/Compatibility/console-fixture.mjs http://127.0.0.1:5080/
```

夹具只向本机服务读取中文和英文消息，使用六条模拟管道、两张宽表和 47 行差异展示原有页面。它只接受 GET，不能用于验证真实执行或配置写入。使用完按 Ctrl+C 停止。
