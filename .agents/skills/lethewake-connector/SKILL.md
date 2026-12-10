---
name: lethewake-connector
description: Guide for adding or modifying a LetheWake source adapter, typed SplitSpec, NameGuard rule, or dialect SqlWriter. Use whenever touching Sources.*, Core/Translation/*SqlWriter.cs, or SplitSpec.
---

# Adding or Modifying a Source Connector

## Mandatory Rules

1. **Never pass raw SQL in `LetheWake.Contracts`**: Extend `SplitSpec` in `src/LetheWake.Contracts/SyncModels.cs` with a new `sealed record` if a new read pattern is required.
2. **Emit SQL only in `src/LetheWake.Core/Translation/`**: Every table, schema, and column identifier must pass `NameGuard.ValidateIdentifier` / `QuoteDouble` / `QuoteBacktick`. Every runtime value must be a `SqlParam`.
3. **High-precision numeric safety**: C# `decimal` overflows beyond 28–29 digits. When reading Oracle `NUMBER(38)` or wide numeric columns, fall back to exact string representation (e.g. `OracleDecimal.ToString()`) so rows never throw `OverflowException`.
4. **Metadata introspection**: Implement `DescribeTableAsync` returning `ColumnSchema` + `SchemaFingerprint.Compute(...)` so `describe --ddl`, column auto-discovery, and schema drift protection work uniformly.

## Implementation Checklist

1. Add or update `SplitSpec` in `LetheWake.Contracts/SyncModels.cs`.
2. Implement `<Dialect>SqlWriter` in `LetheWake.Core/Translation/`.
3. Add offline translation & injection tests in `tests/LetheWake.Tests/SqlTranslationTests.cs`.
4. Implement `ISourceAdapter` in `src/Adapters/LetheWake.Sources.<Dialect>/` delegating all SQL to `<Dialect>SqlWriter`.
5. Register a conditional `<ProjectReference>` and `LETHEWAKE_SOURCE_<DIALECT>` flag in `src/LetheWake.Host.Cli/LetheWake.Host.Cli.csproj` and `Program.cs`.
6. Run `dotnet test LetheWake.slnx` (including `ArchitectureTests`) before finishing.
