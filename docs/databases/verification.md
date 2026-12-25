# Check the data in Doris

Open a pipeline’s comparison tab. Use a writable local console to edit verification and resource settings. Test against a small table first. The target account needs SELECT and both sides need a comparable key. Run a comparison and filter by missing rows, extra rows or changed columns. Key references are randomized per scan.

```powershell
lethewake recovery compare --config ./lethewake.json --table orders
lethewake recovery differences --config ./lethewake.json --table orders --page 1
```

Use the pipeline name for orders. The first command scans both databases. The second reads the latest completed result, 50 entries per page. Check the completion time. A failed scan leaves the previous result intact. The two reads use independent snapshots. Repeat during a quiet window before acting on differences.

## Lost replies

For `recovery_visible_row_mismatch`, inspect the complete `lw_` label, destination and per-batch counts in recovery review. Transaction IDs are separate. Matching whole-table counts cannot prove what happened to each batch. If the database retained load history, enable history reads on the connection and recheck. Enabling recording later may not reconstruct prior loads. Preserve original labels and state while evidence is missing.

## Defaults and limits

- Auto detects incremental readback support. Required insists on it. ReceiptOnly tracks load receipts and skips scheduled comparisons. Losing previously enabled readback pauses by default. With AllowDegraded, certain temporary read errors retain outstanding keys for later verification against the latest expected values. A confirmed mismatch blocks the checkpoint.
- Full upserts can leave extra rows. Null timestamps, late updates and physical deletes can escape timestamp sync. The daemon schedules a comparison every 24 hours by default. StrictHistory pauses sync on observed historical differences until a fresh comparison clears them.
- The default budgets are 128 MiB memory, 8192 MiB temporary storage and 50000 rows per second. Both UTC hours may be blank. Overnight windows work. Measure the 10% latency target under your own load. When the combined inputs reach 65,536 rows, both complete sorted images are sealed locally. The merge checkpoints every 65,536 keys. Retry with the same account, key store and binding to resume the merge. Interrupted live reads require fresh snapshots.
- Oracle timestamp sync must be able to check the database role through V$DATABASE. A shared materialized view log without SEQUENCE$$ cannot supply a safe sequence cursor. Consider an isolated replica and do not edit the log directly.
- Shared tables default to reporting only. Selecting exclusive ownership alone cannot authorize deletion from independent observations. Review other writers and boundaries. Eligible Oracle pipelines can rebuild and check an isolated replica before switching.
- Protect the state directory. SQLite contains pending keys and the adjacent .audit directory holds comparison reports. If publication is uncertain, retain .replicas receipts and intent, verify the actual Doris view and retry with the current generation.
