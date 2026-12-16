# Benchmark results and test conditions

[LetheWake](../../README.md) · [简体中文](benchmarks.zh-CN.md)

Local runs with test data in isolated MySQL 8.4, Oracle Free, and Doris 4.1.3 environments verified timestamp-based incremental syncs, Oracle log-based incremental syncs, daily partition checks, and partition rebuilds. The throughput figures below cover only the MySQL-to-Doris path.

On 2026-12-13, the benchmark ran on a single host with isolated MySQL 8.4 and Doris 4.1.3 instances and one Doris replica. The full sync transferred 10 million rows with 3 columns using 4 readers and 2 writers. Each batch held up to 50,000 rows or 8 MiB. Writes used Zstd compression and connected directly to the BE. Timings cover the sync engine only and exclude data generation and result verification.

| Scenario | Elapsed time | Throughput | P95 PUT latency per batch | Peak working set |
| --- | ---: | ---: | ---: | ---: |
| Standard full sync, two runs | 12.24–12.95 s | 772,000–817,000 rows/s | 139–159 ms | 113.8–114.5 MiB |
| Additional 100 ms delay per batch on the write side | 20.90 s | 479,000 rows/s | 218 ms | 112.5 MiB |

A concurrent test initialized two tables with 100,000 rows each, then updated 5,000 rows per table in each round. The 600 rounds took about 9 minutes and finished with 0 unfinished batches and 0 pending items. The final source and destination hashes matched row by row for both tables. For production capacity planning, repeat the measurements with your actual row widths, network, concurrency, and replica count.
