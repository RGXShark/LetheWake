# Prepare a Doris destination

[LetheWake](../../README.md) · [简体中文](doris.zh-CN.md)

Use a test database and a dedicated account. The examples use `ods_mfg`. Ask the database owner to confirm which operations the account may perform.

| Connection | Example entries | What to verify |
| --- | --- | --- |
| Doris | Query host `fe.example.com`, query port `9030`, FE HTTP URL `http://fe.example.com:8030`, database `ods_mfg`, dedicated writer account | Replace the example IPs and user. Separate multiple FE URLs with commas. Confirm Stream Load can reach the BE nodes. Check `BeHttpEndpoints` when using direct BE connections. |

1. Verify the FE query port and the FE HTTP URL from the LetheWake host. Stream Load must also reach the BE nodes.
2. Confirm that the account can inspect the target schema and load rows. If the DBA manages DDL, give them the reviewed [DDL template](../../configs/doris-4.0-ddl-template.sql). Check key order, partition column, replica count and database names before use.
3. For a first run, use only a base table. Partition replacement, view creation and refresh require separate permissions. Run a read-only check before enabling repairs.

[Connection setup](../configuration/connections.md) · [First sync walkthrough](../getting-started/first-sync.md)
