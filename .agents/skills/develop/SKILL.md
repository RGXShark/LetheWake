---
name: develop
description: Developing LetheWake itself — module blast-radius map, cheapest per-edit dotnet test/build verification loop, target-gated publish checks, and Linux runtime guardrails. Use before editing shared contracts/core/csproj files or when verifying a change is ready to commit.
---

# Developing LetheWake

LetheWake has 10 small C# projects (`LetheWake.slnx`) and sub-second automated gates. Do not guess blast radius or run slow full publishes on every edit—pick the smallest gate below first, then run the full done gate.

## 1. Module Blast-Radius Map (Allowed Dependencies Only)

| Layer / Project | May Reference | Blast Radius When Edited |
|---|---|---|
| `LetheWake.Contracts` | *(none — zero deps)* | All projects + JSON config compatibility (`configs/*.json`) |
| `LetheWake.Core` | `Contracts` only *(zero DB drivers)* | All 3 hosts (`Cli`, `Web`, `Watchdog`) + all tests |
| `Adapters/*` (`Oracle`, `MySql`, `Doris`, `Sqlite`) | `Contracts` + `Core` + own driver | Only `Host.Cli` & `Host.Web` via `LetheWakeTargets` condition |
| `LetheWake.Host.Watchdog` | `Contracts` + `Core` only *(zero adapters/NuGet)* | Out-of-process alerting & `deploy/lethewake-*.service` |
| `LetheWake.Host.Cli` / `Host.Web` | `Contracts` + `Core` + gated `Adapters/*` | CLI commands / Web REST API & `wwwroot/` |

> Connector/SQL changes also follow `lethewake-connector`; Doris DDL/Stream Load/MV/healing changes also follow `lethewake-doris-ops`.

## 2. Cheapest Per-Edit Verification Loop

| What you changed | Fastest proving command |
|---|---|
| `Core/Translation/*SqlWriter.cs` or `NameGuard` | `dotnet test LetheWake.slnx --filter "FullyQualifiedName~SqlTranslationTests\|ArchitectureTests"` |
| `Core/Localization/Messages.cs` or `Host.Web/wwwroot/` | `dotnet test LetheWake.slnx --filter "FullyQualifiedName~LocalizationTests"` |
| `Diagnostics/` or `Host.Watchdog/` | `dotnet test LetheWake.slnx --filter "FullyQualifiedName~WatchdogTests\|ArchitectureTests"` |
| `DorisRowEncoder` or streaming pipeline hot path | `dotnet test LetheWake.slnx -c Release --filter "FullyQualifiedName~DorisRowEncoderTests\|SyntheticEndToEndTests"` |
| Any `.csproj` or `LetheWakeTargets` condition | `dotnet test LetheWake.slnx --filter "FullyQualifiedName~ArchitectureTests"` + trimmed publish check below |

## 3. Target-Gated & Linux Publish Verification

Run when touching `.csproj`, `Program.cs` `#if` guards, or release packaging (use `+`, never `,`, so PowerShell does not split MSBuild properties):

```powershell
# Verify mysql+doris bundle contains zero Oracle assemblies
dotnet publish src/LetheWake.Host.Cli -c Release -p:LetheWakeTargets=mysql+doris -o artifacts/check-mysql
# Expect empty:
Get-ChildItem artifacts/check-mysql -Filter "*Oracle*"

# Linux self-contained single-file publish (no runtime needed on target host)
dotnet publish src/LetheWake.Host.Cli      -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false -p:LetheWakeTargets=all -o artifacts/linux-x64-cli
dotnet publish src/LetheWake.Host.Watchdog -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishReadyToRun=false -o artifacts/linux-x64-watchdog
```

Clean up `artifacts/` before committing (or verify it stays gitignored).

## 4. Done Gate & Linux Production Guardrails

Before claiming done or committing:
1. Run `dotnet test LetheWake.slnx -c Release` — all unit, architecture, localization, watchdog, and 20k/100k synthetic E2E tests must pass.
2. Check zero regressions on hard invariants:
   - No raw SQL outside `src/LetheWake.Core/Translation/*SqlWriter.cs`.
   - No plaintext secrets in configs or logs; use `*Env` variables via `CredentialResolver`.
   - No `FileOptions.DeleteOnClose` on lock files (breaks Linux `flock` inode locking).
   - No silent `catch {}` swallowing alert/error diagnostics; log full exceptions via `IDiagnosticLog`.
   - Keep `deploy/lethewake*.service` aligned with `TZ=Asia/Shanghai` and CLI flags.
