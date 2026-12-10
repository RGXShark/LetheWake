---
name: lethewake-doris-ops
description: Reference for Apache Doris 4.x DDL conventions, Stream Load protocol rules, atomic partition healing, and Async Materialized View orchestration in LetheWake.
---

# Doris 4.x Operations & Modeling Rules

## Table Modeling Rules

1. **ODS Fact Tables (10M+ rows)**:
   - Model: `UNIQUE KEY(<pk...>, <partition_col>)` with `"enable_unique_key_merge_on_write" = "true"`.
   - Partition column **must** be an immutable creation timestamp (`AUTO PARTITION BY RANGE (date_trunc(col, 'day')) ()`), **never** a mutable `update_time`.
   - Doris requires all `UNIQUE KEY` columns to appear first in the `CREATE TABLE` column list in key order (enforced by `DorisSqlWriter.WriteCreateTableDdl`).
2. **Dimension Tables**: `UNIQUE KEY(<pk...>)` without partitioning.
3. **Wide Tables (DWS / ADS)**: Express multi-table joins and aggregations as Doris 4.x `CREATE MATERIALIZED VIEW ... REFRESH AUTO ON MANUAL PARTITION BY (...)` aligned with the fact table's daily partition.

## Stream Load Wire Contract

- `AllowAutoRedirect = false` on `HttpClient`: manually re-send Basic Auth and Stream Load headers on FE -> BE `307` redirects.
- Delimiters: `column_separator: \x01`, `line_delimiter: \x02`, `format: csv` (immune to commas/newlines in MES/OA text fields).
- Deletes: `merge_type: MERGE`, trailing `__DORIS_DELETE_SIGN__` column (`0` upsert, `1` delete).
- Compression: default `zstd` via .NET 11 native `ZstandardStream` (`compress_type: zstd`).
- Idempotency: deterministic `label` per batch (`<table_prefix>_<runToken>_b<seq>`); treat `Label Already Exists` and `Publish Timeout` appropriately.

## Atomic Partition Self-Healing

1. `ADD TEMPORARY PARTITION tp_<day>_<ts> VALUES [('YYYY-MM-DD 00:00:00'), ('YYYY-MM-DD+1 00:00:00'))`.
2. Stream Load the single day's source data with header `temporary_partitions: tp_<day>_<ts>`.
3. `ALTER TABLE ... REPLACE PARTITION (<formal>) WITH TEMPORARY PARTITION (<temp>)` (clears deleted ghost rows atomically with zero read downtime).
4. Always `DROP TEMPORARY PARTITION IF EXISTS` in catch path on failure.
5. Trigger `REFRESH MATERIALIZED VIEW <mv> AUTO` after healing succeeds.
