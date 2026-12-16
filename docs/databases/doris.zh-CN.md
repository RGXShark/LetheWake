# 准备 Doris 目标库

[LetheWake](../../README.zh-CN.md) · [English](doris.md)

先用测试库和专用账户，示例库名为 `ods_mfg`。请 DBA 按实际操作核对权限。

| 连接 | 表单示例 | 需要替换的内容 |
| --- | --- | --- |
| Doris | 查询主机 `fe.example.com`、查询端口 `9030`、FE HTTP 地址 `http://fe.example.com:8030`、库 `ods_mfg`、专用写入账户 | 替换示例 IP 和用户。多个 FE 地址用英文逗号分隔。确认 Stream Load 所需的 BE 地址可达，直连 BE 时另核对 `BeHttpEndpoints` |

1. 从 LetheWake 所在机器检查 FE 查询端口和 FE HTTP 地址。Stream Load 还需要能访问 BE 节点。
2. 核对账户能否查看目标结构和导入数据。由 DBA 管理建表时，先审核 [DDL 模板](../../configs/doris-4.0-ddl-template.sql)中的键顺序、分区列、副本数和库名，再交给 DBA。
3. 首次只验证基表。分区替换、创建和刷新物化视图需分别确认权限。先做只读巡检，再考虑自动修复。

[连接配置](../configuration/connections.zh-CN.md) · [首次同步教程](../getting-started/first-sync.zh-CN.md)
