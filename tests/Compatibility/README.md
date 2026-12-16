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

## 免安装包验收

在 Windows 上用 PowerShell 7.2+、Python 3、.NET 11 SDK 和已还原的 NuGet 缓存执行 `./deploy/Build-Distribution.ps1 -RunId local-check`。输出位于 `artifacts/distributions/local-check/`，保留独立 SDK 包和 SHA-256 清单。构建使用离线缓存，正式发布前另行核查依赖通告。

将 Windows ZIP 解压到新目录，指定 Playwright 模块后运行 `node tests/Compatibility/desktop.cjs <解压后的LetheWake-win-x64目录>`。脚本只创建自己的临时项目，检查 5→7→7、定时进程启停、项目重开、V1 迁移副本和原文件保留。Linux 在解压后运行 `python3 tests/Release/portable_smoke.py <解压后的LetheWake-linux-x64目录>`。测试工具本身的 Python 和 Node 依赖不属于产品运行依赖。

## 本机连接管理回归

先构建 Release 版本的 CLI 和 Web，复用上文的 Playwright 环境。运行 `node tests/Compatibility/database-editor.cjs`。测试使用临时项目和独立的 `LETHEWAKE_CREDENTIAL_HOME`，在回环地址启动 Web，通过合成数据验证 V1 报错入口、变量名修改、加密保存、重启、CLI 映射、V2 引导、只读限制和版本冲突。不会读取业务库，成功也不代表已验证数据库权限。

## README 截图夹具

先按[本地启动步骤](../../README.md)打开独立 Web 服务。另开一个终端运行下面的命令，使用它打印的新回环地址访问演示页面。

```bash
node tests/Compatibility/console-fixture.mjs http://127.0.0.1:5080/
node tests/Compatibility/console-fixture.mjs http://127.0.0.1:5080/ en-US
```

两条命令任选一条，分别生成中文和英文演示数据。截图前确认界面语言与示例数据一致。中文截图放在 `docs/screenshots/`，英文截图放在 `docs/screenshots/en/`，保持文件名相同。

夹具只向本机服务读取中文和英文消息，使用六条模拟管道、两张宽表和 47 行差异展示原有页面。它只接受 GET，不能用于验证真实执行或配置写入。使用完按 Ctrl+C 停止。
