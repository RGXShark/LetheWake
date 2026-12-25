using System.Reflection;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;

namespace LetheWake.Host.Cli;

internal sealed record CliPreflightCheckView
{
    public required string Code { get; init; }
    public required string Category { get; init; }
    public required string Status { get; init; }
    public bool BlocksOperation { get; init; }
    public string EvidenceSource { get; init; } = string.Empty;
    public IReadOnlyList<string> AffectedColumns { get; init; } = [];
    public string? NextStepCode { get; init; }
    public string? Detail { get; init; }
    public required string Reason { get; init; }
    public required string NextStep { get; init; }
    public required string Group { get; init; }
    public required string JumpTarget { get; init; }
}

internal sealed record CliPreflightGroupedView
{
    public required IReadOnlyList<CliPreflightCheckView> Blockers { get; init; }
    public required IReadOnlyList<CliPreflightCheckView> Warnings { get; init; }
    public required IReadOnlyList<CliPreflightCheckView> Ready { get; init; }
    public required IReadOnlyList<CliPreflightCheckView> Unknown { get; init; }
}

internal sealed record CliPreflightCompressionView
{
    public required string Intent { get; init; }
    public required string IntentMode { get; init; }
    public required string Configured { get; init; }
    public string? Mode { get; init; }
    public string? Effective { get; init; }
    public bool Degraded { get; init; }
    public string? DegradedReason { get; init; }
    public string? DegradedReasonText { get; init; }
    public bool Verified { get; init; }
    public bool AutoVerified { get; init; }
    public bool ProbeSupported { get; init; }
    public string? ReasonCode { get; init; }
    public string? EvidenceSummary { get; init; }
}

internal sealed record CliPreflightCreateTargetView
{
    public bool SeparateConfirmationRequired { get; init; } = true;
    public bool TargetMissing { get; init; }
    public required string Hint { get; init; }
    public int DdlStatements { get; init; }
}

internal sealed record CliPreflightSourceProbeView
{
    public bool HasCapabilityProbe { get; init; }
    public required string MlogSequenceState { get; init; }
    public string? MlogBlockerCode { get; init; }
}

internal sealed record CliPreflightReportView
{
    public required string ProjectName { get; init; }
    public required string TableName { get; init; }
    public string? PipelineId { get; init; }
    public string? MappingHash { get; init; }
    public string? TargetKey { get; init; }
    public required string TargetTable { get; init; }
    public string? ConfigVersion { get; init; }
    public string? CatalogVersion { get; init; }
    public required string Operation { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; }
    public required string TraceId { get; init; }
    public required string Verdict { get; init; }
    public bool CanProceed { get; init; }
    public string? PrimaryBlockerCode { get; init; }
    public required string PrimaryCode { get; init; }
    public required string PrimaryReason { get; init; }
    public required string PrimaryNextStep { get; init; }
    public required IReadOnlyList<CliPreflightCheckView> Checks { get; init; }
    public required CliPreflightGroupedView Grouped { get; init; }
    public required CliPreflightCompressionView Compression { get; init; }
    public required CliPreflightCreateTargetView CreateTarget { get; init; }
    public required CliPreflightSourceProbeView SourceProbe { get; init; }
    public string? SourceProviderId { get; init; }
    public string? TargetProviderId { get; init; }
    public IReadOnlyList<string> AllowedActions { get; init; } = [];
    public IReadOnlyList<string> BlockedActions { get; init; } = [];
    public int FormatVersion { get; init; } = 1;
    public string? EngineVerdict { get; init; }
    public bool IsBlocked => Verdict == "Blocked" || Checks.Any(check => check.BlocksOperation);
}

internal static partial class Program
{
    static partial void TryDispatchW3Preflight(CliCommandContext ctx, ref Task<int>? task)
    {
        if (string.Equals(ctx.Command, "preflight", StringComparison.OrdinalIgnoreCase))
        {
            task = RunW3PreflightAsync(ctx);
        }
    }

    private static async Task<int> RunW3PreflightAsync(CliCommandContext ctx)
    {
        try
        {
            var rawOperation = GetOption(ctx.Args, "--op");
            var operation = PreflightOperation.SyncFull;
            if (!string.IsNullOrWhiteSpace(rawOperation) &&
                !TryParseW3PreflightOperation(rawOperation, out operation))
            {
                Console.Error.WriteLine(Messages.Format(ctx.Language, "cli.preflight.invalidOp", rawOperation));
                return 2;
            }

            if (ctx.Targets.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(ctx.TableFilter))
                {
                    Console.Error.WriteLine(Messages.Format(ctx.Language, "cli.preflight.invalidTable",
                        ctx.TableFilter));
                }
                else
                {
                    Console.Error.WriteLine(Messages.Format(ctx.Language, "cli.no_tables", "*"));
                }

                return 2;
            }

            var views = new List<CliPreflightReportView>(ctx.Targets.Count);
            foreach (var table in ctx.Targets)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var view = await LoadW3PreflightViewAsync(ctx, table, operation);
                views.Add(view);
            }

            if (HasFlag(ctx.Args, "--json"))
            {
                if (views.Count == 1)
                {
                    Json(views[0]);
                }
                else
                {
                    var counts = new
                    {
                        total = views.Count,
                        ready = views.Count(view => view.Verdict == "Ready"),
                        blocked = views.Count(view => view.Verdict == "Blocked"),
                        warning = views.Count(view => view.Verdict == "Warning"),
                        unknown = views.Count(view => view.Verdict == "Unknown")
                    };
                    var overall = counts.blocked > 0 ? "Blocked"
                        : counts.unknown > 0 ? "Unknown"
                        : counts.warning > 0 ? "Warning"
                        : "Ready";
                    Json(new
                    {
                        projectName = ctx.Config.ProjectName,
                        configVersion = ctx.Initial.Version,
                        catalogVersion = ctx.Registry.CatalogVersion,
                        operation = WireW3PreflightOperation(operation),
                        verdict = overall,
                        canProceed = views.All(view => view.CanProceed),
                        counts,
                        checkedAtUtc = views.Max(view => view.CheckedAtUtc),
                        traceId = NewW3PreflightTraceId(),
                        results = views
                    });
                }
            }
            else
            {
                foreach (var view in views)
                {
                    WriteW3PreflightText(ctx.Language, view);
                }
            }

            return views.All(view => view.CanProceed) ? 0 : 1;
        }
        catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine(Messages.Get(ctx.Language, "cli.cancelled"));
            return 130;
        }
    }

    private static async Task<CliPreflightReportView> LoadW3PreflightViewAsync(
        CliCommandContext ctx,
        TableSyncConfig table,
        PreflightOperation operation)
    {
        PreflightReport report;
        try
        {
            report = await ctx.Engine.PreflightAsync(ctx.Config, table, operation,
                ctx.CancellationToken);
        }
        catch (InvalidOperationException error)
        {
            var code = FailureCode(error.Message);
            if (code is null)
            {
                // An un-coded InvalidOperationException is an unexpected failure; let the
                // existing CLI fatal path report it instead of fabricating a preflight block.
                throw;
            }

            report = BuildW3EngineFailureReport(ctx, table, operation, code);
        }

        return await BuildW3PreflightReportAsync(ctx, table, report);
    }

    private static PreflightReport BuildW3EngineFailureReport(
        CliCommandContext ctx,
        TableSyncConfig table,
        PreflightOperation operation,
        string code)
    {
        var plan = TablePlan.Create(ctx.Config, table);
        var check = new PreflightCheckItem
        {
            Code = code,
            Category = W3EngineFailureCategory(code),
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = true,
            EvidenceSource = "engine_preflight_exception",
            AffectedColumns = [],
            NextStepCode = code,
            Detail = "reason=" + code
        };
        var report = PreflightEvaluator.Evaluate(new PreflightEvaluationContext
        {
            Operation = operation,
            ProjectName = ctx.Config.ProjectName,
            TableName = table.Name,
            TargetTable = table.TargetTable,
            PipelineId = plan.PipelineId,
            MappingHash = plan.MappingHash,
            ConfigVersion = ctx.Initial.Version,
            SourceProviderId = PlanCompiler.SourceId(ctx.Config, table),
            TargetProviderId = PlanCompiler.TargetId(ctx.Config, table),
            CheckedAtUtc = DateTimeOffset.UtcNow
        }, [check]);
        var action = W3PreflightActionFor(operation);
        var allowed = report.AllowedActions
            .Where(item => !string.Equals(item, action, StringComparison.Ordinal))
            .ToArray();
        var blocked = report.BlockedActions.ToList();
        if (!blocked.Contains(action, StringComparer.Ordinal))
        {
            blocked.Add(action);
        }

        return report with
        {
            AllowedActions = allowed,
            BlockedActions = blocked
        };
    }

    private static string W3EngineFailureCategory(string code) => code switch
    {
        "update_column_missing" or "update_time_column_not_found" or
            "update_time_column_missing" or "partition_column_missing" => "strategy",
        "column_not_found" => "mapping",
        "primary_key_missing" or "source_schema_changed" => "source",
        _ => "engine"
    };

    private static async Task<CliPreflightReportView> BuildW3PreflightReportAsync(
        CliCommandContext ctx,
        TableSyncConfig table,
        PreflightReport report)
    {
        var (compression, compressionCheck) = await DescribeW3CompressionAsync(ctx, table, report.Operation);
        if (compressionCheck is not null &&
            !report.Checks.Any(check => string.Equals(check.Code, compressionCheck.Code, StringComparison.Ordinal)))
        {
            var checks = report.Checks.ToList();
            checks.Add(compressionCheck);
            report = PreflightEvaluator.Evaluate(new PreflightEvaluationContext
            {
                Operation = report.Operation,
                ProjectName = ctx.Config.ProjectName,
                TableName = table.Name,
                TargetTable = table.TargetTable,
                PipelineId = report.PipelineId,
                MappingHash = report.MappingHash,
                ConfigVersion = ctx.Initial.Version,
                SourceProviderId = report.SourceProviderId,
                TargetProviderId = report.TargetProviderId,
                CheckedAtUtc = report.CheckedAtUtc
            }, checks);
        }

        var catalog = Messages.GetCatalog(ctx.Language);
        var views = report.Checks.Select(check => W3PreflightCheckView(check, catalog, ctx.Language)).ToArray();
        var grouped = new CliPreflightGroupedView
        {
            Blockers = views.Where(check => check.Group == "blocker").ToArray(),
            Warnings = views.Where(check => check.Group == "warning").ToArray(),
            Ready = views.Where(check => check.Group == "ready").ToArray(),
            Unknown = views.Where(check => check.Group == "unknown").ToArray()
        };
        var plan = TablePlan.Create(ctx.Config, table);
        var primary = views.FirstOrDefault(check => check.Group == "blocker")
            ?? views.FirstOrDefault(check => check.Group == "unknown")
            ?? views.FirstOrDefault(check => check.Group == "warning")
            ?? views.FirstOrDefault();
        var sourceHasProbe = W3SourceHasCapabilityProbe(ctx.Config, table, ctx.Registry);
        var (mlogState, mlogCode) = W3MlogSequenceState(report, table, sourceHasProbe);
        var action = W3PreflightActionFor(report.Operation);
        var canProceed = report.AllowedActions.Contains(action, StringComparer.Ordinal);
        var targetMissing = report.Checks.Any(check =>
            check.Code is "target_table_missing" or "target_table_missing_creatable");
        var checkedAt = report.CheckedAtUtc == default ? DateTimeOffset.UtcNow : report.CheckedAtUtc;

        return new CliPreflightReportView
        {
            ProjectName = string.IsNullOrWhiteSpace(report.ProjectName) ? ctx.Config.ProjectName : report.ProjectName,
            TableName = string.IsNullOrWhiteSpace(report.TableName) ? table.Name : report.TableName,
            PipelineId = report.PipelineId ?? plan.PipelineId,
            MappingHash = report.MappingHash ?? plan.MappingHash,
            TargetKey = plan.TargetKey,
            TargetTable = string.IsNullOrWhiteSpace(report.TargetTable) ? table.TargetTable : report.TargetTable,
            ConfigVersion = ctx.Initial.Version,
            CatalogVersion = ctx.Registry.CatalogVersion,
            Operation = WireW3PreflightOperation(report.Operation),
            CheckedAtUtc = checkedAt,
            TraceId = NewW3PreflightTraceId(),
            Verdict = W3PreflightVerdict(report.Verdict),
            CanProceed = canProceed,
            PrimaryBlockerCode = report.PrimaryBlockerCode,
            PrimaryCode = primary?.Code ?? "preflight_ready",
            PrimaryReason = primary?.Reason ?? Messages.Get(ctx.Language, "w3.preflight.readyReason"),
            PrimaryNextStep = primary?.NextStep ?? Messages.Get(ctx.Language, "w3.preflight.readyNextStep"),
            Checks = views,
            Grouped = grouped,
            Compression = compression,
            CreateTarget = new CliPreflightCreateTargetView
            {
                SeparateConfirmationRequired = true,
                TargetMissing = targetMissing,
                Hint = Messages.Format(ctx.Language, "w3.preflight.createTarget.hint", table.TargetTable),
                DdlStatements = 0
            },
            SourceProbe = new CliPreflightSourceProbeView
            {
                HasCapabilityProbe = sourceHasProbe,
                MlogSequenceState = mlogState,
                MlogBlockerCode = mlogCode
            },
            SourceProviderId = report.SourceProviderId,
            TargetProviderId = report.TargetProviderId,
            AllowedActions = report.AllowedActions,
            BlockedActions = report.BlockedActions,
            FormatVersion = report.FormatVersion,
            EngineVerdict = report.Verdict.ToString()
        };
    }

    private static CliPreflightCheckView W3PreflightCheckView(
        PreflightCheckItem check,
        IReadOnlyDictionary<string, string> catalog,
        AppLanguage language)
    {
        var group = check.BlocksOperation ? "blocker"
            : check.Status is PreflightCheckStatus.Unknown or PreflightCheckStatus.NotChecked ? "unknown"
            : check.Status == PreflightCheckStatus.Unsatisfied ? "warning"
            : "ready";
        var reason = catalog.TryGetValue("preflight.code." + check.Code, out var existingReason)
            ? existingReason
            : catalog.TryGetValue("w3.preflight.code." + check.Code, out var w3Reason)
                ? w3Reason
                : Messages.Format(language, "w3.preflight.checkReasonFallback", check.Code);
        return new CliPreflightCheckView
        {
            Code = check.Code,
            Category = check.Category,
            Status = check.Status.ToString(),
            BlocksOperation = check.BlocksOperation,
            EvidenceSource = check.EvidenceSource,
            AffectedColumns = check.AffectedColumns,
            NextStepCode = check.NextStepCode,
            Detail = check.Detail,
            Reason = reason,
            NextStep = W3ResolveNextStep(check, catalog, language),
            Group = group,
            JumpTarget = W3JumpTarget(check)
        };
    }

    private static string W3ResolveNextStep(
        PreflightCheckItem check,
        IReadOnlyDictionary<string, string> catalog,
        AppLanguage language)
    {
        var raw = check.NextStepCode?.Trim();
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (raw.StartsWith("preflight.next.", StringComparison.Ordinal) ||
                raw.StartsWith("w3.preflight.next.", StringComparison.Ordinal))
            {
                candidates.Add(raw);
            }
            else
            {
                candidates.Add("preflight.next." + raw);
                candidates.Add("w3.preflight.next." + raw);
            }
        }

        candidates.Add("preflight.next." + check.Code);
        candidates.Add("w3.preflight.next." + check.Code);
        foreach (var candidate in candidates)
        {
            if (catalog.TryGetValue(candidate, out var text) && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return Messages.Get(language, "w3.preflight.noNextStep");
    }

    private static string W3JumpTarget(PreflightCheckItem check)
    {
        var category = (check.Category ?? string.Empty).ToLowerInvariant();
        var code = check.Code ?? string.Empty;
        if (category == "mapping") return "mapping";
        if (category == "recovery") return "recovery";
        if (category == "target")
        {
            if (code is "target_table_missing" or "target_table_missing_creatable") return "create-target";
            if (code is "target_connection_unavailable" or "target_authentication_failed" or
                "target_permission_denied" or "target_probe_timeout" or "target_probe_unavailable" or
                "target_probe_not_supported" or "target_probe_failed" or "target_metadata_unavailable" or
                "target_write_privilege_unknown" or "target_database_missing" or
                "target_key_evidence_unavailable") return "connection";
            return "table-editor";
        }
        if (category == "compression") return "connection";
        if (category == "source")
        {
            if (code is "source_permission_denied" or "source_read_only" or "source_role_unknown" or
                "source_capability_unobserved" or "source_boundary_unavailable" or "source_time_in_future" or
                "replication_lag_unverified" or "source_capability_unavailable") return "connection";
            return "table-editor";
        }
        return "table-editor";
    }

    private static async Task<(CliPreflightCompressionView View, PreflightCheckItem? Check)>
        DescribeW3CompressionAsync(CliCommandContext ctx, TableSyncConfig table, PreflightOperation operation)
    {
        var intent = ctx.Config.Doris.CompressionMode?.ToString() ?? "Legacy";
        var configured = ctx.Config.Doris.Compression.ToString();
        var probeSupported = false;
        try
        {
            var provider = ctx.Registry.Resolve("sink", PlanCompiler.TargetId(ctx.Config, table));
            probeSupported = W3SupportsCompressionProbe(provider);
            var result = await RunCompressionResolver.ResolveAsync(ctx.Config, table, provider,
                ctx.CancellationToken);
            if (CompressionNegotiationRules.CanCompress(result))
            {
                var fallback = result.ReasonCode.StartsWith(
                    RunCompressionResolver.AutoFallbackNoneCode + ":", StringComparison.Ordinal);
                var degradedReason = fallback
                    ? result.ReasonCode
                    : intent == "Auto" && !probeSupported
                        ? "compression_auto_probe_not_supported"
                        : null;
                return (new CliPreflightCompressionView
                {
                    Intent = intent,
                    IntentMode = intent,
                    Configured = configured,
                    Mode = result.Mode.ToString(),
                    Effective = result.Effective.ToString(),
                    Degraded = degradedReason is not null,
                    DegradedReason = degradedReason,
                    DegradedReasonText = W3CompressionReasonText(ctx.Language, degradedReason),
                    Verified = result.IsVerified && !result.Blocked,
                    AutoVerified = result.Mode == CompressionSelectionMode.Auto &&
                                   result.IsVerified && !result.Blocked &&
                                   result.ReasonCode == CompressionNegotiationCodes.AutoVerified,
                    ProbeSupported = probeSupported,
                    ReasonCode = result.ReasonCode,
                    EvidenceSummary = result.EvidenceSummary
                }, null);
            }

            return W3CompressionFailure(ctx, operation, intent, configured, probeSupported,
                result.ReasonCode, result.EvidenceSummary);
        }
        catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var code = FailureCode(ex.Message) ?? "compression_resolution_failed";
            return W3CompressionFailure(ctx, operation, intent, configured, probeSupported, code, null);
        }
    }

    private static (CliPreflightCompressionView View, PreflightCheckItem? Check) W3CompressionFailure(
        CliCommandContext ctx,
        PreflightOperation operation,
        string intent,
        string configured,
        bool probeSupported,
        string code,
        string? evidence)
    {
        var view = new CliPreflightCompressionView
        {
            Intent = intent,
            IntentMode = intent,
            Configured = configured,
            Mode = null,
            Effective = null,
            Degraded = true,
            DegradedReason = code,
            DegradedReasonText = W3CompressionReasonText(ctx.Language, code),
            Verified = false,
            AutoVerified = false,
            ProbeSupported = probeSupported,
            ReasonCode = code,
            EvidenceSummary = evidence
        };
        if (operation is not (PreflightOperation.SyncFull or PreflightOperation.SyncIncremental or
            PreflightOperation.ScheduledSync or PreflightOperation.InspectAutoHeal or
            PreflightOperation.RebuildPartition))
        {
            return (view, null);
        }

        return (view, new PreflightCheckItem
        {
            Code = code,
            Category = "compression",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = true,
            EvidenceSource = "run_compression_resolver",
            NextStepCode = code,
            Detail = "reason=" + code
        });
    }

    private static bool W3SupportsCompressionProbe(IProvider provider)
    {
        if (provider is IRunCompressionCapabilityProbe) return true;
        var property = provider.GetType().GetProperty("Adapter",
            BindingFlags.Instance | BindingFlags.Public);
        return property?.GetValue(provider) is IRunCompressionCapabilityProbe;
    }

    private static string? W3CompressionReasonText(AppLanguage language, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var catalog = Messages.GetCatalog(language);
        var candidates = new List<string> { "w3.preflight.compression.reason." + reason };
        if (reason.StartsWith(RunCompressionResolver.AutoFallbackNoneCode + ":", StringComparison.Ordinal))
        {
            candidates.Add("w3.preflight.compression.reason." +
                reason[(RunCompressionResolver.AutoFallbackNoneCode.Length + 1)..]);
        }
        else if (reason.Contains(':'))
        {
            candidates.Add("w3.preflight.compression.reason." + reason[..reason.IndexOf(':')]);
        }

        foreach (var candidate in candidates)
        {
            if (catalog.TryGetValue(candidate, out var text)) return text;
        }

        return Messages.Get(language, "w3.preflight.compression.reasonUnknown");
    }

    private static bool W3SourceHasCapabilityProbe(
        LetheWakeConfig config,
        TableSyncConfig table,
        IConnectorRegistry registry)
    {
        try
        {
            var provider = registry.Resolve("source", PlanCompiler.SourceId(config, table));
            if (provider.Descriptor.Id is not (BuiltInIds.Oracle or BuiltInIds.MySql)) return false;
            var property = provider.GetType().GetProperty("Adapter",
                BindingFlags.Instance | BindingFlags.Public);
            return property?.GetValue(provider) is ISourceCapabilityProbe;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static (string State, string? BlockerCode) W3MlogSequenceState(
        PreflightReport report,
        TableSyncConfig table,
        bool hasProbe)
    {
        if (table.IncrementalStrategy != IncrementalStrategy.OracleMlog)
        {
            return ("not_applicable", null);
        }

        if (!hasProbe)
        {
            return ("probe_not_supported", null);
        }

        var mlogCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            StrategyAdvisor.MlogSequenceColumnMissingCode,
            StrategyAdvisor.MlogSharedNotDedicatedCode,
            StrategyAdvisor.MlogCoverageUnobservableCode,
            StrategyAdvisor.MlogUnclosedSequenceGapsCode,
            StrategyAdvisor.SourceCapabilityUnobservedCode,
            StrategyAdvisor.MySqlCapabilityFactsUnavailableCode
        };
        var findings = report.Checks.Where(check => mlogCodes.Contains(check.Code) ||
            check.Code.StartsWith("mlog_", StringComparison.Ordinal)).ToArray();
        if (findings.Any(check => check.Code is StrategyAdvisor.SourceCapabilityUnobservedCode or
                StrategyAdvisor.MySqlCapabilityFactsUnavailableCode))
        {
            return ("probe_returned_unknown", null);
        }

        var blocked = findings.FirstOrDefault(check => check.BlocksOperation);
        return blocked is not null ? ("blocked", blocked.Code) : ("observed", null);
    }

    private static string W3PreflightVerdict(PreflightVerdict verdict) => verdict switch
    {
        PreflightVerdict.Ready => "Ready",
        PreflightVerdict.Blocked => "Blocked",
        PreflightVerdict.AllowedWithWarnings => "Warning",
        PreflightVerdict.NeedsVerification => "Unknown",
        _ => "Unknown"
    };

    private static string W3PreflightActionFor(PreflightOperation operation) => operation switch
    {
        PreflightOperation.SyncFull => "sync_full",
        PreflightOperation.SyncIncremental => "sync_incremental",
        PreflightOperation.ScheduledSync => "scheduled_sync",
        PreflightOperation.InspectReadOnly => "inspect_readonly",
        PreflightOperation.InspectAutoHeal => "inspect_auto_heal",
        PreflightOperation.RebuildPartition => "rebuild_partition",
        PreflightOperation.RecoveryVerify => "recovery_verify",
        PreflightOperation.CreateTarget => "create_target",
        _ => "unknown_operation"
    };

    private static string WireW3PreflightOperation(PreflightOperation operation) => operation switch
    {
        PreflightOperation.SyncFull => "sync-full",
        PreflightOperation.SyncIncremental => "sync-inc",
        PreflightOperation.ScheduledSync => "scheduled-sync",
        PreflightOperation.InspectReadOnly => "inspect-readonly",
        PreflightOperation.InspectAutoHeal => "inspect-heal",
        PreflightOperation.RebuildPartition => "rebuild-partition",
        PreflightOperation.RecoveryVerify => "recovery-verify",
        PreflightOperation.CreateTarget => "create-target",
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static bool TryParseW3PreflightOperation(string value, out PreflightOperation operation)
    {
        operation = default;
        var normalized = value.Trim().ToLowerInvariant().Replace('_', '-');
        switch (normalized)
        {
            case "full":
            case "sync":
            case "sync-full":
                operation = PreflightOperation.SyncFull;
                return true;
            case "inc":
            case "incremental":
            case "sync-inc":
            case "sync-incremental":
                operation = PreflightOperation.SyncIncremental;
                return true;
            case "scheduled":
            case "scheduled-sync":
                operation = PreflightOperation.ScheduledSync;
                return true;
            case "inspect":
            case "inspect-readonly":
                operation = PreflightOperation.InspectReadOnly;
                return true;
            case "heal":
            case "inspect-heal":
            case "inspect-auto-heal":
                operation = PreflightOperation.InspectAutoHeal;
                return true;
            case "rebuild":
            case "rebuild-partition":
                operation = PreflightOperation.RebuildPartition;
                return true;
            case "create-target":
            case "create":
                operation = PreflightOperation.CreateTarget;
                return true;
            default:
                return false;
        }
    }

    private static string NewW3PreflightTraceId() => Guid.NewGuid().ToString("N");

    private static void WriteW3PreflightText(AppLanguage language, CliPreflightReportView view)
    {
        Console.WriteLine(Messages.Format(language, "cli.preflight.table", view.TableName, view.TargetTable));
        Console.WriteLine(Messages.Format(language, "cli.preflight.operation",
            Messages.Get(language, W3OperationMessageKey(view.Operation))));
        Console.WriteLine(Messages.Format(language, "cli.preflight.verdict",
            Messages.Get(language, "w3.preflight.verdict." + view.Verdict),
            Messages.Get(language, view.CanProceed ? "cli.preflight.yes" : "cli.preflight.no")));
        Console.WriteLine(Messages.Format(language, "cli.preflight.primary", view.PrimaryCode, view.PrimaryReason));
        Console.WriteLine(Messages.Format(language, "cli.preflight.nextStep", view.PrimaryNextStep));
        Console.WriteLine(Messages.Format(language, "cli.preflight.checkedAt", view.CheckedAtUtc.ToString("O")));
        Console.WriteLine(Messages.Format(language, "cli.preflight.traceId", view.TraceId));
        WriteW3PreflightGroup(language, "blockers", view.Grouped.Blockers);
        WriteW3PreflightGroup(language, "warnings", view.Grouped.Warnings);
        WriteW3PreflightGroup(language, "ready", view.Grouped.Ready);
        WriteW3PreflightGroup(language, "unknown", view.Grouped.Unknown);
        var compression = view.Compression;
        Console.WriteLine(Messages.Format(language, "cli.preflight.compression",
            compression.Intent, compression.Configured, compression.Mode ?? "—", compression.Effective ?? "—"));
        if (compression.Degraded)
        {
            Console.WriteLine(Messages.Format(language, "cli.preflight.compressionDegraded",
                compression.DegradedReasonText ?? Messages.Get(language, "w3.preflight.compression.reasonUnknown"),
                compression.DegradedReason ?? "—"));
        }
        else
        {
            Console.WriteLine(Messages.Get(language, "cli.preflight.compressionNotDegraded"));
        }

        Console.WriteLine(Messages.Format(language, "cli.preflight.compressionVerified",
            Messages.Get(language, compression.Verified ? "cli.preflight.yes" : "cli.preflight.no"),
            Messages.Get(language, compression.AutoVerified ? "cli.preflight.yes" : "cli.preflight.no")));
        Console.WriteLine(Messages.Format(language, "cli.preflight.createTarget",
            W3BoolText(view.CreateTarget.TargetMissing),
            W3BoolText(view.CreateTarget.SeparateConfirmationRequired)));
        Console.WriteLine(Messages.Format(language, "cli.preflight.sourceProbe",
            W3BoolText(view.SourceProbe.HasCapabilityProbe),
            Messages.Get(language, W3MlogMessageKey(view.SourceProbe.MlogSequenceState))));
    }

    private static string W3BoolText(bool value) =>
        value ? "true" : "false";

    private static void WriteW3PreflightGroup(
        AppLanguage language,
        string group,
        IReadOnlyList<CliPreflightCheckView> checks)
    {
        Console.WriteLine(Messages.Format(language, "cli.preflight.group",
            Messages.Get(language, "w3.preflight.group." + group), checks.Count));
        if (checks.Count == 0)
        {
            Console.WriteLine("  " + Messages.Get(language, "cli.preflight.groupEmpty"));
            return;
        }

        foreach (var check in checks)
        {
            Console.WriteLine(Messages.Format(language, "cli.preflight.checkLine",
                check.Code, Messages.Get(language, "w3.preflight.status." + check.Status), check.Reason));
            if (!string.IsNullOrWhiteSpace(check.NextStep))
            {
                Console.WriteLine(Messages.Format(language, "cli.preflight.checkNext", check.NextStep));
            }

            if (check.AffectedColumns.Count > 0)
            {
                Console.WriteLine(Messages.Format(language, "cli.preflight.checkColumns",
                    string.Join(", ", check.AffectedColumns)));
            }
        }
    }

    private static string W3OperationMessageKey(string operation) => operation switch
    {
        "sync-full" => "w3.preflight.op.syncFull",
        "sync-inc" => "w3.preflight.op.syncInc",
        "scheduled-sync" => "w3.preflight.op.scheduledSync",
        "inspect-readonly" => "w3.preflight.op.inspectReadonly",
        "inspect-heal" => "w3.preflight.op.inspectHeal",
        "rebuild-partition" => "w3.preflight.op.rebuildPartition",
        "create-target" => "w3.preflight.op.createTarget",
        _ => "w3.preflight.op.syncFull"
    };

    private static string W3MlogMessageKey(string state) => state switch
    {
        "not_applicable" => "w3.preflight.mlog.notApplicable",
        "probe_not_supported" => "w3.preflight.mlog.probeNotSupported",
        "probe_returned_unknown" => "w3.preflight.mlog.probeUnknown",
        "observed" => "w3.preflight.mlog.observed",
        "blocked" => "w3.preflight.mlog.blocked",
        _ => "w3.preflight.mlog.unknown"
    };
}
