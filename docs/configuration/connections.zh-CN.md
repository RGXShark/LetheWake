# 配置数据库连接

[LetheWake](../../README.zh-CN.md) · [English](connections.md)

每条连接只选一种凭据来源。选择「本机加密保存」后，无需再设置系统环境变量。服务使用其他账户运行时，可用环境变量，或在服务账户下重新绑定。

**第一次看到三条红色的 `missing_secret_env` 时，Web 已经启动成功。** 示例里有两条读取连接和一个写入目标，名称指向环境变量。只看页面或体验离线示例可以跳过这一步。要连接真实数据，先用测试库和 `configs/local.demo.json` 副本。

## 从网页配置

1. 在运行 Web 的电脑上打开启动窗口打印的地址，点击右上角 **连接管理**，也可在 **测连通** 后点击缺凭据的 **配置连接**。远程访问和禁止编辑时，此编辑器不可用。
2. 用示例时直接编辑 `mes_oracle` 或 `wms_mysql`，再编辑 `Doris`。如果只用一种源，只需配置要运行的那条管道和目标。总览仍会检查所有已配置连接，未使用的示例可能继续报错。执行前按管道名选择单表。
3. 选择 **本机加密保存**，按下表填入实际参数和密码。点击 **测试连接** 可以先验证草稿。测试不会保存配置或同步数据。点击 **保存连接** 并确认，再打开这条连接，选择 **保留现有凭据** 复测。更换登录信息时重新填写，原密码不会回显。
4. 在 **同步管道 → 管道详情** 检查结构和预览。连接成功只说明登录探测通过。表读取、目标写入、分区替换和视图刷新权限要分别核对。

| 连接 | 表单示例 | 需要替换的内容 |
| --- | --- | --- |
| Oracle | `oracle.example.com`、`1521`、`ORCLPDB1`、`mes_ro` | 默认填写 Service Name。仅 DBA 提供 SID 时勾选 **使用 SID**。`MES` 是表所属 schema，在管道里配置 |
| MySQL | `mysql.example.com`、`3306`、`wms`、`wms_ro` | 数据库名决定未指定 schema 时的默认库，端口以实际部署为准 |
| Doris | 查询主机 `fe.example.com`、查询端口 `9030`、FE HTTP 地址 `http://fe.example.com:8030`、库 `ods_mfg`、专用写入账户 | 替换示例 IP 和用户。多个 FE 地址用英文逗号分隔。确认 Stream Load 所需的 BE 地址可达，直连 BE 时另核对 `BeHttpEndpoints` |

| Oracle 连接 | MySQL 连接 |
| :---: | :---: |
| [![配置 Oracle 服务名和登录信息](../screenshots/connections.jpg)](../screenshots/connections.jpg) | [![配置 MySQL 库名和登录信息](../screenshots/mysql.jpg)](../screenshots/mysql.jpg) |

本机保存会在配置的 `ConnectionStringEnv` 或 `PasswordEnv` 中写入 `LETHEWAKE_LOCAL_` 开头的引用。LetheWake 从运行账户的本地应用数据目录读取加密记录，系统环境变量保持不变。请使用同一台机器、同一操作系统账户和同一份配置运行 Web、CLI 和守护进程。可在启动前统一指定绝对路径 `LETHEWAKE_CREDENTIAL_HOME`。妥善保护该目录及密钥，不要提交或共享。换机器或账户后需要重新绑定。使用共享机器、容器或不同服务账户时建议由部署方提供环境变量。

## 使用已有 ENV

下方 PowerShell 示例的最后一行适用于已编译的源码目录。使用免安装包时，在解压目录设置相同变量，最后一行改用 `.\Start-LetheWake.cmd`。

源端变量的值是**完整连接字符串**，Doris 变量的值是**密码**。在「使用环境变量」中只填变量名。用 Windows PowerShell 5.1 时，在仓库根目录的同一个窗口中依次运行下面的命令。提示输入时填写实际值，示例仅说明格式。已有 Web 进程需先按 `Ctrl+C` 停止，再从设置了变量的窗口启动。只用一种源时可以跳过另一条。

| 变量名 | 输入格式 |
| --- | --- |
| `MES_ORACLE_CONN` | `User Id=mes_ro;Password=<password>;Data Source=oracle.example.com:1521/ORCLPDB1;` |
| `WMS_MYSQL_CONN` | `Server=mysql.example.com;Port=3306;Database=wms;User ID=wms_ro;Password=<password>;` |
| `DORIS_PASSWORD` | 只输入 Doris 账户密码 |

```powershell
$env:MES_ORACLE_CONN = (Get-Credential -UserName 'MES_ORACLE_CONN' -Message 'Paste the full Oracle connection string into the password field').GetNetworkCredential().Password
$env:WMS_MYSQL_CONN = (Get-Credential -UserName 'WMS_MYSQL_CONN' -Message 'Paste the full MySQL connection string into the password field').GetNetworkCredential().Password
$env:DORIS_PASSWORD = (Get-Credential -UserName 'DORIS_PASSWORD' -Message 'Enter the Doris password').GetNetworkCredential().Password
dotnet run --project src/LetheWake.Host.Web -c Release --no-build -- --config "$PWD/configs/local.demo.json" --urls http://127.0.0.1:5080
```

这些变量只对当前 PowerShell 及之后从它启动的子进程生效。其他终端、Windows 服务及 Linux 守护进程需要单独配置并重启。Linux 环境文件见[部署说明](../operations/deployment.zh-CN.md)。Doris 的查询与 HTTP 地址仍需单独填写。不要把真实连接串或密码贴进工单、截图或仓库。

[凭据存储与轮换](../CONNECTIONS.zh-CN.md) · [首次同步教程](../getting-started/first-sync.zh-CN.md)
