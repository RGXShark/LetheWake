# LetheWake

Zero-JVM `.NET 11` (`net11.0`) high-throughput data ferrying, Doris 4.x MV orchestration, and partition reconciliation engine (`Oracle (MES) / MySQL (WMS, OA) -> Apache Doris 4.x`).

**This file is a thin index, not a manual.** All repository skills and local planning/handoff docs are centralized under `.agents/`.

## Layout

```text
lethewake/
├── AGENTS.md                              # This entry index
├── LetheWake.slnx · Directory.Build.props # Solution & shared net11.0 settings
├── .agents/                               # Centralized agent hub (skills + local handoff)
│   ├── skills/
│   │   ├── develop/SKILL.md               # Blast-radius map, per-edit dotnet test loop, target-gated publish & Linux guardrails
│   │   ├── lethewake-connector/SKILL.md   # Adding/modifying source adapters & SqlWriters
│   │   └── lethewake-doris-ops/SKILL.md   # Doris 4.x DDL, Stream Load, MV & partition healing
│   └── handoff/                           # Local-only (gitignored): charter, blueprint, wave task packs
├── configs/
│   ├── lethewake.sample.json              # Sample Oracle + MySQL -> Doris 4.x config
│   └── doris-4.0-ddl-template.sql         # Reference Doris 4.x ODS + Async MV DDL
├── src/
│   ├── LetheWake.Contracts/               # Zero-dependency contracts, typed SplitSpec AST, DTOs
│   ├── LetheWake.Core/                    # Streaming Channel engine, DorisRowEncoder, Localization, Notifications, Translation/*SqlWriter
│   ├── LetheWake.Host.Cli/                # Standalone CLI & daemon host (`lethewake`), target-gated packaging
│   ├── LetheWake.Host.Web/                # Modern bilingual Web Operations Console (`lethewake-web`), target-gated packaging
│   ├── LetheWake.Host.Watchdog/           # Decoupled out-of-process watchdog & crash notifier (`lethewake-watchdog`, zero DB adapters)
│   └── Adapters/                          # Independently target-packaged database/storage adapters
│       ├── LetheWake.Sources.Oracle/      # Pure-managed Oracle adapter (Oracle.ManagedDataAccess.Core)
│       ├── LetheWake.Sources.MySql/       # MySQL adapter (MySqlConnector)
│       ├── LetheWake.Sink.Doris/          # Doris 4.x HTTP Stream Load + MySQL-protocol DDL/MV/partition ops
│       └── LetheWake.Storage.Sqlite/      # Single-file SQLite watermark, history & table-level file lock
└── tests/
    └── LetheWake.Tests/                   # Offline unit, SQL translation, encoder, and architecture-gate tests
```

## Commands

```powershell
dotnet build LetheWake.slnx
dotnet test LetheWake.slnx
dotnet run --project src/LetheWake.Host.Cli -- --help

# Target-specific publish (only bundles selected adapters; e.g., mysql+doris omits Oracle driver completely)
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=oracle+doris -o artifacts/oracle-doris
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=mysql+doris  -o artifacts/mysql-doris
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=all          -o artifacts/all
dotnet publish src/LetheWake.Host.Web -c Release -p:LetheWakeTargets=all          -o artifacts/web-all
dotnet publish src/LetheWake.Host.Watchdog -c Release                             -o artifacts/watchdog
```

CLI exit codes: `0` success, `1` execution failure, `2` invalid arguments / config / target busy, `130` cancelled.

## Non-Negotiable Boundaries (Enforced by `ArchitectureTests`)

1. **Zero JVM, zero raw SQL outside `Translation/`**: Callers and `Core` pass typed `SplitSpec` objects only. All SQL text is emitted exclusively by `src/LetheWake.Core/Translation/*SqlWriter.cs` through `NameGuard`.
2. **Pure Core**: `LetheWake.Contracts` has zero dependencies; `LetheWake.Core` has zero references to database drivers or adapter projects.
3. **No in-engine JOIN/aggregation**: Multi-table joins and wide-table aggregations belong in Apache Doris 4.x (Async Materialized Views / partition SQL), never inside `LetheWake`.
4. **C# conventions**: File-scoped `namespace`, `using` before `namespace`, Allman braces, 4-space indent, `Nullable=enable`, `_camelCase` private fields, `s_camelCase` static fields.
5. **i18n from day one**: Keep error codes machine-readable and language-neutral (`target_busy`, `source_schema_changed`, etc.); all user-facing CLI/UI text must go through `LetheWake.Core.Localization.Messages` with 100% `zh-CN` / `en-US` key parity (enforced by `LocalizationTests`).
