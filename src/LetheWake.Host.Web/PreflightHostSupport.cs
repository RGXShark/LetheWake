using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;
using LetheWake.Core.Transforms;

namespace LetheWake.Host.Web;

/// <summary>One localized failure explanation; all fields come from the shared Messages catalog.</summary>
public sealed record HostFailureMessage(string? Reason, string? NextStep);

/// <summary>
/// Additive host-facing failure envelope. Existing report fields and HTTP status codes stay
/// unchanged; this only describes the machine code, the exact object and the safe next step.
/// </summary>
public sealed record HostFailureDetail
{
    public required string Code { get; init; }
    public required string Table { get; init; }
    public required string TargetTable { get; init; }
    public string? ErrorMessage { get; init; }
    public string? Verdict { get; init; }
    public string? ReasonKey { get; init; }
    public string? Reason { get; init; }
    public string? NextStepCode { get; init; }
    public string? NextStepKey { get; init; }
    public string? NextStep { get; init; }
    public IReadOnlyList<PreflightCheckItem>? Checks { get; init; }
    public IReadOnlyList<string>? AllowedActions { get; init; }
    public IReadOnlyList<string>? BlockedActions { get; init; }
    public IReadOnlyDictionary<string, HostFailureMessage>? Messages { get; init; }
}

public static partial class LetheWakeWebApp
{
    // Same wire shape as the default minimal-API serializer: camelCase names, string enums and
    // case-insensitive reading. It is used only to add the host failure fields to existing reports.
    private static readonly JsonSerializerOptions s_hostReportJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>The first colon-delimited token is the machine code; free text is never adopted.</summary>
    internal static string? FailureCode(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return null;
        }

        var value = errorMessage.Trim();
        var colon = value.IndexOf(':');
        if (colon >= 0)
        {
            value = value[..colon].Trim();
        }

        if (value.Length is < 2 or > 96 || !char.IsAsciiLetter(value[0]))
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))
            {
                return null;
            }
        }

        return value;
    }

    private static string? FailureReasonKey(string code)
    {
        var catalog = Messages.GetCatalog(AppLanguage.ZhCn);
        if (catalog.ContainsKey("preflight.code." + code))
        {
            return "preflight.code." + code;
        }

        return catalog.ContainsKey("error." + code) ? "error." + code : null;
    }

    private static (string? Code, string? Key) FailureNextStep(string? nextStep)
    {
        if (string.IsNullOrWhiteSpace(nextStep))
        {
            return (null, null);
        }

        const string prefix = "preflight.next.";
        var raw = nextStep.Trim();
        var code = raw.StartsWith(prefix, StringComparison.Ordinal) ? raw[prefix.Length..] : raw;
        var key = prefix + code;
        return Messages.GetCatalog(AppLanguage.ZhCn).ContainsKey(key) ? (code, key) : (code.Length == 0 ? null : code, null);
    }

    /// <summary>
    /// Build the bilingual, redacted failure envelope from a machine code and, when available,
    /// the frozen preflight report. The message catalog remains the only source of operator text.
    /// </summary>
    internal static HostFailureDetail BuildFailureDetail(
        string code,
        TableSyncConfig table,
        PreflightReport? report,
        string? errorMessage,
        AppLanguage language)
    {
        PreflightCheckItem? match = null;
        if (report is not null)
        {
            match = report.Checks.FirstOrDefault(c =>
                        string.Equals(c.Code, code, StringComparison.Ordinal) && c.BlocksOperation)
                    ?? report.Checks.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.Ordinal));
        }

        var (nextCode, nextKey) = FailureNextStep(match?.NextStepCode);
        if (nextKey is null)
        {
            var directKey = "preflight.next." + code;
            if (Messages.GetCatalog(AppLanguage.ZhCn).ContainsKey(directKey))
            {
                nextCode = code;
                nextKey = directKey;
            }
        }

        var reasonKey = FailureReasonKey(code);
        var zhReason = reasonKey is null ? null : Messages.Get(AppLanguage.ZhCn, reasonKey);
        var enReason = reasonKey is null ? null : Messages.Get(AppLanguage.EnUs, reasonKey);
        // Existing error.* hints are already actionable. Use the same catalog text as the safe
        // next step when the preflight vocabulary has no dedicated preflight.next.* entry.
        var zhNext = nextKey is not null
            ? Messages.Get(AppLanguage.ZhCn, nextKey)
            : reasonKey?.StartsWith("error.", StringComparison.Ordinal) == true ? zhReason : null;
        var enNext = nextKey is not null
            ? Messages.Get(AppLanguage.EnUs, nextKey)
            : reasonKey?.StartsWith("error.", StringComparison.Ordinal) == true ? enReason : null;
        var zh = new HostFailureMessage(zhReason, zhNext);
        var en = new HostFailureMessage(enReason, enNext);
        var selected = language == AppLanguage.ZhCn ? zh : en;
        var messages = new Dictionary<string, HostFailureMessage>(StringComparer.Ordinal)
        {
            ["zh-CN"] = zh,
            ["en-US"] = en
        };

        return new HostFailureDetail
        {
            Code = code,
            Table = table.Name,
            TargetTable = table.TargetTable,
            ErrorMessage = errorMessage,
            Verdict = report?.Verdict.ToString(),
            ReasonKey = reasonKey,
            Reason = selected.Reason,
            NextStepCode = nextCode,
            NextStepKey = nextKey,
            NextStep = selected.NextStep,
            Checks = report?.Checks,
            AllowedActions = report?.AllowedActions,
            BlockedActions = report?.BlockedActions,
            Messages = messages
        };
    }

    /// <summary>
    /// Best-effort additive failure detail for an already-completed engine failure. The preflight
    /// query is read-only and is used only when the shared catalog knows the machine code.
    /// </summary>
    internal static async Task<HostFailureDetail?> DescribeFailureAsync(
        ISyncEngineService engine,
        LetheWakeConfig config,
        TableSyncConfig table,
        string? errorMessage,
        PreflightOperation operation,
        CancellationToken ct)
    {
        var code = FailureCode(errorMessage);
        if (code is null)
        {
            return null;
        }

        PreflightReport? report = null;
        if (engine is SyncEngineService sync &&
            FailureReasonKey(code)?.StartsWith("preflight.code.", StringComparison.Ordinal) == true)
        {
            try
            {
                report = await sync.PreflightAsync(config, table, operation, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The original report already explains the failure. A secondary display-only
                // preflight must never replace or mask it.
                report = null;
            }
        }

        return BuildFailureDetail(code, table, report, errorMessage, Messages.Resolve(null, config.Language));
    }

    /// <summary>Serialize an existing report unchanged and append the host failure fields on failure.</summary>
    internal static JsonObject ReportWithFailure<T>(T report, HostFailureDetail? failure)
    {
        var node = JsonSerializer.SerializeToNode(report, s_hostReportJson)!.AsObject();
        if (failure is null)
        {
            return node;
        }

        node["failure"] = JsonSerializer.SerializeToNode(failure, s_hostReportJson);
        node["code"] = failure.Code;
        node["table"] = failure.Table;
        node["targetTable"] = failure.TargetTable;
        node["reasonKey"] = failure.ReasonKey;
        node["reason"] = failure.Reason;
        node["nextStepCode"] = failure.NextStepCode;
        node["nextStepKey"] = failure.NextStepKey;
        node["nextStep"] = failure.NextStep;
        if (failure.Checks is not null)
        {
            node["checks"] = JsonSerializer.SerializeToNode(failure.Checks, s_hostReportJson);
        }

        if (failure.AllowedActions is not null)
        {
            node["allowedActions"] = JsonSerializer.SerializeToNode(failure.AllowedActions, s_hostReportJson);
        }

        if (failure.BlockedActions is not null)
        {
            node["blockedActions"] = JsonSerializer.SerializeToNode(failure.BlockedActions, s_hostReportJson);
        }

        return node;
    }

    /// <summary>
    /// Read-only target readiness through the public optional capability on the built-in sink.
    /// This is the same instance (and the same delegation) used by the Core IBatchTarget bridge.
    /// A missing capability returns (null, false), never a fabricated ready result.
    /// </summary>
    internal static async Task<(TargetReadinessFacts? Facts, bool Supported)> ProbeTargetReadinessAsync(
        IDorisSink? sink,
        DorisSinkConfig config,
        TableSyncConfig table,
        TableSchema? schema,
        CancellationToken ct)
    {
        if (sink is not ITargetReadinessProbe probe)
        {
            return (null, false);
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            return (await probe.ProbeTargetReadinessAsync(config, table, schema, ct), true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // No facts is an Unknown/unavailable target probe, handled by FromTargetReadiness.
            return (null, true);
        }
    }

    internal static PreflightReport EvaluateTargetReadiness(
        LetheWakeConfig config,
        TableSyncConfig table,
        TablePlan plan,
        string? configVersion,
        PreflightOperation operation,
        TargetReadinessFacts? facts,
        bool supported)
    {
        var checks = PreflightEvaluator.FromTargetReadiness(operation, facts, supported);
        var context = new PreflightEvaluationContext
        {
            Operation = operation,
            ProjectName = config.ProjectName,
            TableName = table.Name,
            TargetTable = table.TargetTable,
            PipelineId = plan.PipelineId,
            ConfigVersion = configVersion,
            MappingHash = plan.MappingHash,
            SourceProviderId = PlanCompiler.SourceId(config, table),
            TargetProviderId = PlanCompiler.TargetId(config, table),
            CheckedAtUtc = DateTimeOffset.UtcNow
        };
        return PreflightEvaluator.Evaluate(context, checks);
    }

    internal static string RefusalCode(PreflightReport report) =>
        report.PrimaryBlockerCode
        ?? report.Checks.FirstOrDefault(c => c.BlocksOperation)?.Code
        ?? report.Checks.FirstOrDefault()?.Code
        ?? "target_probe_unavailable";

    /// <summary>
    /// 409 Conflict body for a target creation refused by the frozen preflight. It carries the
    /// exact object, reason code, checks and safe next step and never mutates the existing table.
    /// </summary>
    internal static JsonObject CreateTargetFailurePayload(
        LetheWakeConfig config,
        TableSyncConfig table,
        TablePlan plan,
        string? configVersion,
        PreflightReport report)
    {
        var code = RefusalCode(report);
        var detail = BuildFailureDetail(code, table, report, null, Messages.Resolve(null, config.Language));
        var payload = new JsonObject
        {
            ["error"] = code,
            ["code"] = code,
            ["table"] = table.Name,
            ["targetTable"] = table.TargetTable,
            ["verdict"] = report.Verdict.ToString(),
            ["allowed"] = report.AllowedActions.Contains("create_target", StringComparer.Ordinal),
            ["reasonKey"] = detail.ReasonKey,
            ["reason"] = detail.Reason,
            ["nextStepCode"] = detail.NextStepCode,
            ["nextStepKey"] = detail.NextStepKey,
            ["nextStep"] = detail.NextStep,
            ["configVersion"] = report.ConfigVersion ?? configVersion,
            ["mappingHash"] = plan.MappingHash,
            ["pipelineId"] = plan.PipelineId,
            ["checks"] = JsonSerializer.SerializeToNode(report.Checks, s_hostReportJson),
            ["allowedActions"] = JsonSerializer.SerializeToNode(report.AllowedActions, s_hostReportJson),
            ["blockedActions"] = JsonSerializer.SerializeToNode(report.BlockedActions, s_hostReportJson),
            ["preflight"] = JsonSerializer.SerializeToNode(report, s_hostReportJson),
            ["failure"] = JsonSerializer.SerializeToNode(detail, s_hostReportJson)
        };
        return payload;
    }

    /// <summary>
    /// Result of a guarded create followed by an immediate read-only probe. Creation success is
    /// reported separately from readiness; a missing or incompatible post-create probe is never
    /// silently treated as Ready.
    /// </summary>
    internal static JsonObject CreateTargetCreatedPayload(
        LetheWakeConfig config,
        TableSyncConfig table,
        TablePlan plan,
        string? configVersion,
        TargetReadinessFacts? facts,
        bool supported)
    {
        var report = EvaluateTargetReadiness(config, table, plan, configVersion,
            PreflightOperation.InspectReadOnly, facts, supported);
        var ready = facts?.State == TargetReadinessState.Ready;
        var code = ready ? facts!.Code : facts?.Code ?? RefusalCode(report);
        var detail = BuildFailureDetail(code, table, report, null, Messages.Resolve(null, config.Language));
        return new JsonObject
        {
            ["ok"] = true,
            ["created"] = true,
            ["table"] = table.Name,
            ["targetTable"] = table.TargetTable,
            ["state"] = facts?.State.ToString(),
            ["probeState"] = facts?.State.ToString(),
            ["code"] = code,
            ["ready"] = ready,
            ["verifiedReady"] = ready,
            ["verdict"] = report.Verdict.ToString(),
            ["reasonKey"] = detail.ReasonKey,
            ["reason"] = detail.Reason,
            ["nextStepCode"] = detail.NextStepCode,
            ["nextStepKey"] = detail.NextStepKey,
            ["nextStep"] = detail.NextStep,
            ["checks"] = JsonSerializer.SerializeToNode(report.Checks, s_hostReportJson),
            ["preflight"] = JsonSerializer.SerializeToNode(report, s_hostReportJson),
            ["failure"] = JsonSerializer.SerializeToNode(detail, s_hostReportJson),
            ["readiness"] = JsonSerializer.SerializeToNode(facts, s_hostReportJson)
        };
    }

    /// <summary>
    /// Compile the final transform projection for guarded target creation. A table without a
    /// transform chain uses the table/schema pair exactly like the sync engine's preflight; a V2
    /// transform chain exposes its final output table and schema to the gate and to the DDL writer.
    /// </summary>
    internal static TransformChain? CompileCreateTargetTransforms(
        LetheWakeConfig config,
        TableSyncConfig table,
        TableSchema schema,
        IConnectorRegistry registry)
    {
        if (table.Transforms.Count == 0)
        {
            return null;
        }

        var projected = schema with
        {
            Columns = SchemaFingerprint.Project(schema, table),
            Fingerprint = SchemaFingerprint.ComputeProjection(schema, table)
        };
        var source = registry.Resolve("source", PlanCompiler.SourceId(config, table));
        var target = registry.Resolve("sink", PlanCompiler.TargetId(config, table));
        return TransformChain.Compile(table, projected, registry, source.Descriptor.Has("appendOnly"),
            target.Descriptor.Has("delete"));
    }

    /// <summary>
    /// Equivalent of Core's internal <c>PlanCompiler.Binding</c> for this assembly. The execution
    /// gate compares this string with the binding recorded by the sync engine, so the same fields,
    /// declaration order and lowercase SHA-256 hex are required.
    /// </summary>
    internal static string? CreateTargetPlanBinding(
        LetheWakeConfig config,
        TableSyncConfig table,
        IConnectorRegistry registry,
        string? outputFingerprint)
    {
        if (table.Transforms.Count == 0 &&
            (PlanCompiler.SourceId(config, table) is BuiltInIds.MySql or BuiltInIds.Oracle) &&
            PlanCompiler.TargetId(config, table) == BuiltInIds.Doris)
        {
            return null;
        }

        string Key(string role, string id) => registry.Entries.Single(e =>
            e.Descriptor.Role == role && e.Descriptor.Id == id).Digest;
        var material = new
        {
            Protocol = 1,
            Output = outputFingerprint,
            Source = Key("source", PlanCompiler.SourceId(config, table)),
            Target = Key("sink", PlanCompiler.TargetId(config, table)),
            Transforms = table.Transforms.Select(t => Key("transform", t.ProviderId)),
            table.BatchRowCount,
            table.MaxBatchBytes,
            table.Parallelism,
            table.WriteParallelism
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(material)));
    }

    /// <summary>
    /// 409 Conflict body for an invalid, expired, replayed, mismatched or configuration-stale
    /// creation approval. It keeps the same structured preflight envelope as a gate refusal and
    /// reports a fixed blocked verdict with zero allowed create actions.
    /// </summary>
    internal static JsonObject CreateTargetApprovalFailurePayload(
        LetheWakeConfig config,
        TableSyncConfig table,
        TablePlan plan,
        string? configVersion,
        string code)
    {
        var check = new PreflightCheckItem
        {
            Code = code,
            Category = "approval",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = true,
            EvidenceSource = "create_target_approval",
            // The shared catalog has one safe action for every stale/expired/replayed/mismatched
            // approval (and refreshing the description also resolves a configuration conflict).
            NextStepCode = PreflightEvaluator.NextStepKeyPrefix + "refresh_describe_and_reconfirm_create_target",
            Detail = "reason=" + code
        };
        var report = PreflightEvaluator.Evaluate(new PreflightEvaluationContext
        {
            Operation = PreflightOperation.CreateTarget,
            ProjectName = config.ProjectName,
            TableName = table.Name,
            TargetTable = table.TargetTable,
            PipelineId = plan.PipelineId,
            ConfigVersion = configVersion,
            MappingHash = plan.MappingHash,
            SourceProviderId = PlanCompiler.SourceId(config, table),
            TargetProviderId = PlanCompiler.TargetId(config, table),
            CheckedAtUtc = DateTimeOffset.UtcNow
        }, new[] { check });
        var payload = CreateTargetFailurePayload(config, table, plan, configVersion, report);
        if (string.Equals(code, CreateTargetApprovalCodes.Invalid, StringComparison.Ordinal))
        {
            // W207's legacy assertion expects the pre-token vocabulary for an unknown token.
            // The precise machine code is still carried in code and failure.code.
            payload["error"] = CreateTargetApprovalCodes.ConfigChanged;
        }

        return payload;
    }
}

/// <summary>
/// One original <see cref="PreflightCheckItem"/> with the host presentation fields added at the
/// same level. Existing fields keep their original names, types and meaning; no check is dropped
/// or merged with another independent cause.
/// </summary>
public sealed record PreflightCheckView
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
    /// <summary>blocker / warning / ready / unknown (singular, one bucket per check).</summary>
    public required string Group { get; init; }
    /// <summary>connection / mapping / recovery / create-target / table-editor.</summary>
    public required string JumpTarget { get; init; }
}

/// <summary>Four independent display groups; the arrays contain the same enriched check objects.</summary>
public sealed record PreflightGroupedView
{
    public required IReadOnlyList<PreflightCheckView> Blockers { get; init; }
    public required IReadOnlyList<PreflightCheckView> Warnings { get; init; }
    public required IReadOnlyList<PreflightCheckView> Ready { get; init; }
    public required IReadOnlyList<PreflightCheckView> Unknown { get; init; }
}

/// <summary>
/// Compression intent, the actual run-level decision for this operation, and the reason when
/// the configured intent could not be honoured. Effective is null when no decision exists;
/// it is never replaced with a zero/empty algorithm.
/// </summary>
public sealed record PreflightCompressionView
{
    /// <summary>Configured selection intent: Auto / Explicit / Legacy (mode omitted historically).</summary>
    public required string Intent { get; init; }
    public required string IntentMode { get; init; }
    public required string Configured { get; init; }
    public string? Mode { get; init; }
    public string? Effective { get; init; }
    public bool Degraded { get; init; }
    public string? DegradedReason { get; init; }
    public string? DegradedReasonText { get; init; }
    public bool Verified { get; init; }
    /// <summary>True only for a positively verified Auto negotiation (not an explicit fallback).</summary>
    public bool AutoVerified { get; init; }
    public bool ProbeSupported { get; init; }
    public string? ReasonCode { get; init; }
    public string? EvidenceSummary { get; init; }
}

public sealed record PreflightCreateTargetView
{
    public bool SeparateConfirmationRequired { get; init; } = true;
    public bool TargetMissing { get; init; }
    public required string Hint { get; init; }
    public int DdlStatements { get; init; }
}

public sealed record PreflightSourceProbeView
{
    public bool HasCapabilityProbe { get; init; }
    /// <summary>not_applicable / probe_not_supported / probe_returned_unknown / observed / blocked.</summary>
    public required string MlogSequenceState { get; init; }
    public string? MlogBlockerCode { get; init; }
}

/// <summary>
/// Additive W3 preflight response. The old report fields stay available; Verdict uses the W3
/// operator vocabulary (Ready / Blocked / Warning / Unknown) and CanProceed is derived from the
/// engine's own allowed-action list, never from a host-side shortcut.
/// </summary>
public sealed record PreflightReportView
{
    public required string ProjectName { get; init; }
    public required string TableName { get; init; }
    public string? PipelineId { get; init; }
    public string? MappingHash { get; init; }
    public string? TargetKey { get; init; }
    public required string TargetTable { get; init; }
    public string? ConfigVersion { get; init; }
    public string? CatalogVersion { get; init; }
    /// <summary>Canonical operation wire name, e.g. sync-full or scheduled-sync.</summary>
    public required string Operation { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; }
    public required string TraceId { get; init; }
    public required string Verdict { get; init; }
    public bool CanProceed { get; init; }
    public string? PrimaryBlockerCode { get; init; }
    public required string PrimaryCode { get; init; }
    public required string PrimaryReason { get; init; }
    public required string PrimaryNextStep { get; init; }
    public required IReadOnlyList<PreflightCheckView> Checks { get; init; }
    public required PreflightGroupedView Grouped { get; init; }
    public required PreflightCompressionView Compression { get; init; }
    public required PreflightCreateTargetView CreateTarget { get; init; }
    public required PreflightSourceProbeView SourceProbe { get; init; }

    // Compatibility fields from the W2 PreflightReport.
    public string? SourceProviderId { get; init; }
    public string? TargetProviderId { get; init; }
    public IReadOnlyList<string> AllowedActions { get; init; } = [];
    public IReadOnlyList<string> BlockedActions { get; init; } = [];
    public int FormatVersion { get; init; } = 1;
    /// <summary>The engine-side PreflightVerdict name before the W3 display mapping.</summary>
    public string? EngineVerdict { get; init; }
    public bool IsBlocked => Verdict == "Blocked" || Checks.Any(check => check.BlocksOperation);
}

/// <summary>
/// Single presentation adapter shared by the active Web preflight endpoint. It consumes a
/// PreflightReport produced by the real engine gate; it never reimplements admission. Compression
/// is resolved through the same RunCompressionResolver used before writes; an actually unusable
/// explicit compression is appended as one additional independent check and the same evaluator
/// recomputes the verdict/actions.
/// </summary>
public static class PreflightReportBuilder
{
    public static string WireOperation(PreflightOperation operation) => operation switch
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

    public static bool TryParseOperation(string? value, out PreflightOperation operation)
    {
        operation = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().ToLowerInvariant().Replace('_', '-');
        switch (normalized)
        {
            case "full":
            case "sync":
            case "sync-full":
            case "syncfull":
                operation = PreflightOperation.SyncFull;
                return true;
            case "inc":
            case "incremental":
            case "sync-inc":
            case "syncinc":
            case "sync-incremental":
                operation = PreflightOperation.SyncIncremental;
                return true;
            case "scheduled":
            case "scheduled-sync":
            case "scheduledsync":
                operation = PreflightOperation.ScheduledSync;
                return true;
            case "inspect":
            case "inspect-readonly":
            case "readonly":
                operation = PreflightOperation.InspectReadOnly;
                return true;
            case "heal":
            case "inspect-heal":
            case "inspectautoheal":
            case "auto-heal":
                operation = PreflightOperation.InspectAutoHeal;
                return true;
            case "rebuild":
            case "rebuild-partition":
                operation = PreflightOperation.RebuildPartition;
                return true;
            case "verify":
            case "recovery-verify":
                operation = PreflightOperation.RecoveryVerify;
                return true;
            case "create-target":
            case "createtarget":
            case "create":
                operation = PreflightOperation.CreateTarget;
                return true;
            default:
                return false;
        }
    }

    public static string ActionFor(PreflightOperation operation) => operation switch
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

    public static string NewTraceId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Resolve compression for display/consistency through the same frozen resolver as the write
    /// path. Only explicit/proven-unsupported failures append an independent blocking check; an
    /// Auto fallback to None is a safe decision with Degraded=true and its original reason code.
    /// </summary>
    public static async Task<(PreflightCompressionView View, PreflightCheckItem? Check)> DescribeCompressionAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        PreflightOperation operation,
        IConnectorRegistry registry,
        AppLanguage language,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(registry);

        var intent = config.Doris.CompressionMode?.ToString() ?? "Legacy";
        var configured = config.Doris.Compression.ToString();
        var probeSupported = false;
        try
        {
            var provider = registry.Resolve("sink", PlanCompiler.TargetId(config, table));
            probeSupported = SupportsRunCompressionProbe(provider);
            var result = await RunCompressionResolver.ResolveAsync(config, table, provider, ct);
            if (CompressionNegotiationRules.CanCompress(result))
            {
                var fallback = result.ReasonCode.StartsWith(
                    RunCompressionResolver.AutoFallbackNoneCode + ":", StringComparison.Ordinal);
                var degradedReason = fallback
                    ? result.ReasonCode
                    : intent == "Auto" && !probeSupported
                        ? "compression_auto_probe_not_supported"
                        : null;
                var view = new PreflightCompressionView
                {
                    Intent = intent,
                    IntentMode = intent,
                    Configured = configured,
                    Mode = result.Mode.ToString(),
                    Effective = result.Effective.ToString(),
                    Degraded = degradedReason is not null,
                    DegradedReason = degradedReason,
                    DegradedReasonText = CompressionReasonText(language, degradedReason),
                    Verified = result.IsVerified && !result.Blocked,
                    AutoVerified = result.Mode == CompressionSelectionMode.Auto &&
                                   result.IsVerified && !result.Blocked &&
                                   result.ReasonCode == CompressionNegotiationCodes.AutoVerified,
                    ProbeSupported = probeSupported,
                    ReasonCode = result.ReasonCode,
                    EvidenceSummary = result.EvidenceSummary
                };
                return (view, null);
            }

            return CompressionFailure(language, operation, intent, configured, probeSupported,
                result.ReasonCode, result.EvidenceSummary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var code = LetheWakeWebApp.FailureCode(ex.Message) ?? "compression_resolution_failed";
            return CompressionFailure(language, operation, intent, configured, probeSupported, code, null);
        }
    }

    private static (PreflightCompressionView View, PreflightCheckItem? Check) CompressionFailure(
        AppLanguage language,
        PreflightOperation operation,
        string intent,
        string configured,
        bool probeSupported,
        string code,
        string? evidence)
    {
        var view = new PreflightCompressionView
        {
            Intent = intent,
            IntentMode = intent,
            Configured = configured,
            Mode = null,
            Effective = null,
            Degraded = true,
            DegradedReason = code,
            DegradedReasonText = CompressionReasonText(language, code),
            Verified = false,
            AutoVerified = false,
            ProbeSupported = probeSupported,
            ReasonCode = code,
            EvidenceSummary = evidence
        };
        if (!CompressionGatesOperation(operation))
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

    private static bool CompressionGatesOperation(PreflightOperation operation) =>
        operation is PreflightOperation.SyncFull or
            PreflightOperation.SyncIncremental or
            PreflightOperation.ScheduledSync or
            PreflightOperation.InspectAutoHeal or
            PreflightOperation.RebuildPartition;

    private static bool SupportsRunCompressionProbe(IProvider provider)
    {
        if (provider is IRunCompressionCapabilityProbe)
        {
            return true;
        }

        // BuiltInTarget is internal to Core. Its public Adapter property is the only additive
        // identity we need here; the resolver performs the actual capability probe itself.
        var property = provider.GetType().GetProperty("Adapter",
            BindingFlags.Instance | BindingFlags.Public);
        return property?.GetValue(provider) is IRunCompressionCapabilityProbe;
    }

    private static string? CompressionReasonText(AppLanguage language, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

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
            if (catalog.TryGetValue(candidate, out var text))
            {
                return text;
            }
        }

        return Messages.Get(language, "w3.preflight.compression.reasonUnknown");
    }

    /// <summary>Build the W3 response from the engine report without changing any engine check.</summary>
    public static async Task<PreflightReportView> BuildAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        PreflightReport report,
        string? configVersion,
        string? catalogVersion,
        IConnectorRegistry registry,
        AppLanguage language,
        string traceId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(registry);

        var (compression, compressionCheck) =
            await DescribeCompressionAsync(config, table, report.Operation, registry, language, ct);
        if (compressionCheck is not null &&
            !report.Checks.Any(check => string.Equals(check.Code, compressionCheck.Code, StringComparison.Ordinal)))
        {
            var checks = report.Checks.ToList();
            checks.Add(compressionCheck);
            report = PreflightEvaluator.Evaluate(new PreflightEvaluationContext
            {
                Operation = report.Operation,
                ProjectName = config.ProjectName,
                TableName = table.Name,
                TargetTable = table.TargetTable,
                PipelineId = report.PipelineId,
                MappingHash = report.MappingHash,
                ConfigVersion = configVersion ?? report.ConfigVersion,
                SourceProviderId = report.SourceProviderId,
                TargetProviderId = report.TargetProviderId,
                CheckedAtUtc = report.CheckedAtUtc
            }, checks);
        }

        var catalog = Messages.GetCatalog(language);
        var views = report.Checks.Select(check => ToCheckView(check, catalog, language)).ToArray();
        var grouped = new PreflightGroupedView
        {
            Blockers = views.Where(check => check.Group == "blocker").ToArray(),
            Warnings = views.Where(check => check.Group == "warning").ToArray(),
            Ready = views.Where(check => check.Group == "ready").ToArray(),
            Unknown = views.Where(check => check.Group == "unknown").ToArray()
        };
        var plan = TablePlan.Create(config, table);
        var primary = views.FirstOrDefault(check => check.Group == "blocker")
            ?? views.FirstOrDefault(check => check.Group == "unknown")
            ?? views.FirstOrDefault(check => check.Group == "warning")
            ?? views.FirstOrDefault();
        var sourceHasProbe = SourceHasCapabilityProbe(config, table, registry);
        var (mlogState, mlogCode) = MlogSequenceState(report, table, sourceHasProbe);
        var action = ActionFor(report.Operation);
        var canProceed = report.AllowedActions.Contains(action, StringComparer.Ordinal);
        var targetMissing = report.Checks.Any(check =>
            check.Code is "target_table_missing" or "target_table_missing_creatable");
        var checkedAt = report.CheckedAtUtc == default ? DateTimeOffset.UtcNow : report.CheckedAtUtc;

        return new PreflightReportView
        {
            ProjectName = string.IsNullOrWhiteSpace(report.ProjectName) ? config.ProjectName : report.ProjectName,
            TableName = string.IsNullOrWhiteSpace(report.TableName) ? table.Name : report.TableName,
            PipelineId = report.PipelineId ?? plan.PipelineId,
            MappingHash = report.MappingHash ?? plan.MappingHash,
            TargetKey = plan.TargetKey,
            TargetTable = string.IsNullOrWhiteSpace(report.TargetTable) ? table.TargetTable : report.TargetTable,
            ConfigVersion = configVersion ?? report.ConfigVersion,
            CatalogVersion = catalogVersion,
            Operation = WireOperation(report.Operation),
            CheckedAtUtc = checkedAt,
            TraceId = string.IsNullOrWhiteSpace(traceId) ? NewTraceId() : traceId,
            Verdict = MapVerdict(report.Verdict),
            CanProceed = canProceed,
            PrimaryBlockerCode = report.PrimaryBlockerCode,
            PrimaryCode = primary?.Code ?? "preflight_ready",
            PrimaryReason = primary?.Reason ?? Messages.Get(language, "w3.preflight.readyReason"),
            PrimaryNextStep = primary?.NextStep ?? Messages.Get(language, "w3.preflight.readyNextStep"),
            Checks = views,
            Grouped = grouped,
            Compression = compression,
            CreateTarget = new PreflightCreateTargetView
            {
                SeparateConfirmationRequired = true,
                TargetMissing = targetMissing,
                Hint = Messages.Format(language, "w3.preflight.createTarget.hint", table.TargetTable),
                DdlStatements = 0
            },
            SourceProbe = new PreflightSourceProbeView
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

    /// <summary>
    /// A real engine preflight can fail before its normal report exists with a coded
    /// InvalidOperationException (for example update_column_missing). The host presents that same
    /// genuine machine code as one structured blocking check, never as a bare HTTP 400 and never
    /// by replacing it with a fabricated "ready" result. This does not catch unexpected exceptions.
    /// </summary>
    public static PreflightReport BuildEngineFailureReport(
        LetheWakeConfig config,
        TableSyncConfig table,
        PreflightOperation operation,
        string code,
        string? configVersion,
        DateTimeOffset checkedAt)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("engine_failure_code_required", nameof(code));
        }

        var plan = TablePlan.Create(config, table);
        var check = new PreflightCheckItem
        {
            Code = code,
            Category = EngineFailureCategory(code),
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
            ProjectName = config.ProjectName,
            TableName = table.Name,
            TargetTable = table.TargetTable,
            PipelineId = plan.PipelineId,
            MappingHash = plan.MappingHash,
            ConfigVersion = configVersion,
            SourceProviderId = PlanCompiler.SourceId(config, table),
            TargetProviderId = PlanCompiler.TargetId(config, table),
            CheckedAtUtc = checkedAt
        }, [check]);

        // The evaluator keeps the general read-only actions allowed for inspect/verify operations.
        // A coded engine failure still means this requested operation cannot proceed, so the
        // operation-scoped action is explicitly moved to the blocked list.
        var action = ActionFor(operation);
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

    private static string EngineFailureCategory(string code) => code switch
    {
        "update_column_missing" or "update_time_column_not_found" or
            "update_time_column_missing" or "partition_column_missing" => "strategy",
        "column_not_found" => "mapping",
        "primary_key_missing" or "source_schema_changed" => "source",
        _ => "engine"
    };

    private static PreflightCheckView ToCheckView(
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
        var next = ResolveNextStep(check, catalog, language);
        return new PreflightCheckView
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
            NextStep = next,
            Group = group,
            JumpTarget = JumpTargetFor(check)
        };
    }

    private static string ResolveNextStep(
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

    private static string JumpTargetFor(PreflightCheckItem check)
    {
        var category = (check.Category ?? string.Empty).ToLowerInvariant();
        var code = check.Code ?? string.Empty;
        if (category == "mapping")
        {
            return "mapping";
        }

        if (category == "recovery")
        {
            return "recovery";
        }

        if (category == "target")
        {
            if (code is "target_table_missing" or "target_table_missing_creatable")
            {
                return "create-target";
            }

            if (code is "target_connection_unavailable" or "target_authentication_failed" or
                "target_permission_denied" or "target_probe_timeout" or "target_probe_unavailable" or
                "target_probe_not_supported" or "target_probe_failed" or "target_metadata_unavailable" or
                "target_write_privilege_unknown" or "target_database_missing" or
                "target_key_evidence_unavailable")
            {
                return "connection";
            }

            return "table-editor";
        }

        if (category == "compression")
        {
            return "connection";
        }

        if (category == "source")
        {
            if (code is "source_permission_denied" or "source_read_only" or "source_role_unknown" or
                "source_capability_unobserved" or "source_boundary_unavailable" or "source_time_in_future" or
                "replication_lag_unverified" or "source_capability_unavailable")
            {
                return "connection";
            }

            return "table-editor";
        }

        return "table-editor";
    }

    private static string MapVerdict(PreflightVerdict verdict) => verdict switch
    {
        PreflightVerdict.Ready => "Ready",
        PreflightVerdict.Blocked => "Blocked",
        PreflightVerdict.AllowedWithWarnings => "Warning",
        PreflightVerdict.NeedsVerification => "Unknown",
        _ => "Unknown"
    };

    private static bool SourceHasCapabilityProbe(
        LetheWakeConfig config,
        TableSyncConfig table,
        IConnectorRegistry registry)
    {
        try
        {
            var provider = registry.Resolve("source", PlanCompiler.SourceId(config, table));
            // Only built-in legacy adapters pass through SourceReader._legacy (where the optional
            // ISourceCapabilityProbe is detected). External plugin sessions keep their v1 ABI.
            if (provider.Descriptor.Id is not (BuiltInIds.Oracle or BuiltInIds.MySql))
            {
                return false;
            }

            var property = provider.GetType().GetProperty("Adapter",
                BindingFlags.Instance | BindingFlags.Public);
            return property?.GetValue(provider) is ISourceCapabilityProbe;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static (string State, string? BlockerCode) MlogSequenceState(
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
        if (blocked is not null)
        {
            return ("blocked", blocked.Code);
        }

        return ("observed", null);
    }
}
