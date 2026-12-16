# 命令与接口参考

[LetheWake](../../README.zh-CN.md) · [English](commands.md)

## CLI 和 Watchdog

CLI 可加 `--lang zh-CN` 或 `--lang en-US`。退出码 `0` 表示执行成功，`1` 表示执行失败，`2` 表示参数或配置错误，`130` 表示取消。**巡检成功仍可能有差异或跳过项**，应读取报告中的差异数和复核结果。

```text
lethewake check          --config <路径>
lethewake describe       --config <路径> [--table <表名>] [--ddl]
lethewake preview        --config <路径> [--table <表名>] [--limit 20]
lethewake sync-full      --config <路径> [--table <表名>]
lethewake sync-inc       --config <路径> [--table <表名>]
lethewake inspect        --config <路径> [--table <表名>] [--no-heal | --heal]
lethewake pending        --config <路径> [--table <表名>]
lethewake confirm-script --config <路径> --table <表名> --operation <操作ID> --mapping <映射指纹> --confirm-applied
lethewake daemon         --config <路径> [--table <表名>] [--interval-seconds 60] [--inspect-minutes 30]

lethewake-watchdog check        --config <路径>
lethewake-watchdog daemon       --config <路径> [--interval-seconds 60]
lethewake-watchdog notify-crash --config <路径> [--unit lethewake.service] [--reason <原因>] [--log-tail-lines 30]
```

## Web API

下表列出通用接口和 V1 示例配置的管理接口。V2 配置使用 `/api/v2/connections`、`/api/v2/pipelines` 和 `/api/v2/wide-tables` 管理连接、管道和宽表。修改资源前，先通过 `GET /api/plugins` 获取当前版本，请求时带上 `If-Match: "<configVersion>"` 和 `X-Catalog-Version: <catalogVersion>`。

使用外置插件或转换步骤时，调用原有表和任务接口需带上 `X-LetheWake-Format: 2`。网页控制台会自动发送这个请求头。详见 [V2 接口说明](../plugins/OPERATIONS.md#web-api)。

| 用途 | 接口 |
| --- | --- |
| 总览与配置 | `GET /api/overview`、`GET /api/config/sanitized` |
| 连通性、监控与告警 | `POST /api/check`、`POST /api/watchdog/check`、`POST /api/alerts/test` |
| 管道管理（V1 写操作） | `GET /api/tables`、`POST /api/tables`、`PUT /api/tables/{name}`、`DELETE /api/tables/{name}` |
| 结构与样本 | `GET /api/tables/{name}/describe`、`GET /api/tables/{name}/preview` |
| 后台任务 | `POST /api/tasks/run`、`GET /api/tasks`、`POST /api/tasks/{taskId}/cancel` |
| 人工确认 | `POST /api/tables/{name}/pending/{id}/confirm-script`，请求体为 `{"mappingHash":"<当前映射指纹>","confirmedApplied":true}` |
| 同步和巡检历史 | `GET /api/history/sync?onlyFailed=true`、`GET /api/history/inspect?onlyMismatch=true`，均支持 `table` 和 `limit` |
| 日志 | `GET /api/logs`，支持 `source`、`level`、`search` 和 `lines` |
| 宽表管理（V1 写操作） | `GET /api/wide-tables`、`POST /api/wide-tables`、`PUT /api/wide-tables/{name}`、`DELETE /api/wide-tables/{name}` |
| 宽表定义与预览 | `GET /api/wide-tables/{name}/ddl`、`GET /api/wide-tables/{name}/preview` |
| 部署与执行 | `POST /api/wide-tables/{name}/deploy`、`POST /api/wide-tables/{name}/run` |
| 宽表状态与历史 | `GET /api/wide-tables/doris-status`、`GET /api/history/wide-tables?name={name}` |

向 `POST /api/tasks/run` 提交单表只读巡检的请求体如下。返回 `202` 表示任务已受理，完成情况通过 `GET /api/tasks` 查询。

```json
{
  "action": "inspect-readonly",
  "tableName": "mes_work_order"
}
```

[部署与调度](../operations/deployment.zh-CN.md)
