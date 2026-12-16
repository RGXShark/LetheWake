# Command and API reference

[LetheWake](../../README.md) · [简体中文](commands.zh-CN.md)

## CLI and Watchdog

Pass `--lang zh-CN` or `--lang en-US` to the CLI to select a language. Exit code `0` means success, `1` means execution failed, `2` indicates invalid arguments or configuration, and `130` means cancellation. **A successful partition check can still report discrepancies or skipped items.** Review the discrepancy count and the results of any follow-up checks in the report.

```text
lethewake check          --config <path>
lethewake describe       --config <path> [--table <table-name>] [--ddl]
lethewake preview        --config <path> [--table <table-name>] [--limit 20]
lethewake sync-full      --config <path> [--table <table-name>]
lethewake sync-inc       --config <path> [--table <table-name>]
lethewake inspect        --config <path> [--table <table-name>] [--no-heal | --heal]
lethewake pending        --config <path> [--table <table-name>]
lethewake confirm-script --config <path> --table <table-name> --operation <operation-id> --mapping <mapping-hash> --confirm-applied
lethewake daemon         --config <path> [--table <table-name>] [--interval-seconds 60] [--inspect-minutes 30]

lethewake-watchdog check        --config <path>
lethewake-watchdog daemon       --config <path> [--interval-seconds 60]
lethewake-watchdog notify-crash --config <path> [--unit lethewake.service] [--reason <reason>] [--log-tail-lines 30]
```

## Web API

The table below covers the shared endpoints and configuration changes for the V1 sample. For V2 configurations, manage connections, pipelines, and wide tables at `/api/v2/connections`, `/api/v2/pipelines`, and `/api/v2/wide-tables`. To edit a resource, get the current versions from `GET /api/plugins` and send `If-Match: "<configVersion>"` and `X-Catalog-Version: <catalogVersion>` with your request.

When using the original table or task endpoints with external providers or transforms, include `X-LetheWake-Format: 2`. The Web console sends this header automatically. See the [V2 API reference](../plugins/OPERATIONS.md#web-api) for details.

| Purpose | Endpoints |
| --- | --- |
| Overview and configuration | `GET /api/overview`, `GET /api/config/sanitized` |
| Connectivity, monitoring, and alerts | `POST /api/check`, `POST /api/watchdog/check`, `POST /api/alerts/test` |
| Pipelines (V1 edits) | `GET /api/tables`, `POST /api/tables`, `PUT /api/tables/{name}`, `DELETE /api/tables/{name}` |
| Schema and sample data | `GET /api/tables/{name}/describe`, `GET /api/tables/{name}/preview` |
| Background tasks | `POST /api/tasks/run`, `GET /api/tasks`, `POST /api/tasks/{taskId}/cancel` |
| Manual confirmation | `POST /api/tables/{name}/pending/{id}/confirm-script` with request body `{"mappingHash":"<current-mapping-hash>","confirmedApplied":true}` |
| Sync and partition check history | `GET /api/history/sync?onlyFailed=true`, `GET /api/history/inspect?onlyMismatch=true`. Both accept `table` and `limit`. |
| Logs | `GET /api/logs` accepts `source`, `level`, `search`, and `lines`. |
| Wide tables (V1 edits) | `GET /api/wide-tables`, `POST /api/wide-tables`, `PUT /api/wide-tables/{name}`, `DELETE /api/wide-tables/{name}` |
| Wide table definitions and previews | `GET /api/wide-tables/{name}/ddl`, `GET /api/wide-tables/{name}/preview` |
| Deployment and execution | `POST /api/wide-tables/{name}/deploy`, `POST /api/wide-tables/{name}/run` |
| Wide table status and history | `GET /api/wide-tables/doris-status`, `GET /api/history/wide-tables?name={name}` |

To run a read-only partition check on one table, send the following request body to `POST /api/tasks/run`. A `202` response means the server accepted the task. Use `GET /api/tasks` to check whether it completed.

```json
{
  "action": "inspect-readonly",
  "tableName": "mes_work_order"
}
```

[Deployment and scheduling](../operations/deployment.md)
