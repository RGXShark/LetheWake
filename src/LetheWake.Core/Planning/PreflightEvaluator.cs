using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Core.Planning;

/// <summary>
/// Identity and operation context for one read-only preflight report. The caller supplies the
/// already resolved, trusted names and identifiers; this record is not a substitute for the
/// execution binding or the execution-point recheck.
/// </summary>
public sealed record PreflightEvaluationContext
{
    public required PreflightOperation Operation { get; init; }
    public string ProjectName { get; init; } = string.Empty;
    public string TableName { get; init; } = string.Empty;
    public string TargetTable { get; init; } = string.Empty;
    public string? PipelineId { get; init; }
    public string? ConfigVersion { get; init; }
    public string? MappingHash { get; init; }
    public string? SourceProviderId { get; init; }
    public string? TargetProviderId { get; init; }
    public DateTimeOffset? CheckedAtUtc { get; init; }
}

/// <summary>
/// Aggregates independent read-only check items into one deterministic, operation-scoped report.
/// It never removes or merges checks, never treats a metadata lookup as proof of write privilege,
/// and exposes safe read-only actions even when an operation that mutates data is blocked.
/// </summary>
public static class PreflightEvaluator
{
    public const string InspectReadOnlyAction = "inspect_readonly";
    public const string RecoveryVerifyAction = "recovery_verify";
    public const string NextStepKeyPrefix = "preflight.next.";

    private const int MaxCodeLength = 96;
    private const int MaxCategoryLength = 32;
    private const int MaxEvidenceSourceLength = 128;
    private const int MaxNextStepLength = 160;
    private const int MaxIdentifierLength = 128;
    private const int MaxColumnNameLength = 256;

    private static readonly HashSet<string> s_criticalCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "binding",
        "recovery",
        "source",
        "mapping",
        "target",
        "strategy"
    };

    /// <summary>
    /// Aggregate all checks without collapsing independent causes. Blocking always wins; an
    /// Unknown in a critical category requires verification; any other non-blocking Unknown or
    /// Unsatisfied is a warning; NotChecked alone is compatible and does not become a warning.
    /// </summary>
    public static PreflightReport Evaluate(PreflightEvaluationContext context, IReadOnlyList<PreflightCheckItem> checks)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(checks);

        var cleanChecks = new PreflightCheckItem[checks.Count];
        for (var index = 0; index < checks.Count; index++)
        {
            var check = checks[index] ?? throw new ArgumentException("preflight_check_item_required", nameof(checks));
            cleanChecks[index] = SanitizeCheck(check);
        }

        var verdict = ComputeVerdict(cleanChecks);
        var (allowed, blocked) = ComputeActions(context.Operation, verdict, cleanChecks);
        var checkedAt = (context.CheckedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        return new PreflightReport
        {
            Operation = context.Operation,
            Verdict = verdict,
            ProjectName = SafeMetadata(context.ProjectName, MaxIdentifierLength) ?? string.Empty,
            TableName = SafeMetadata(context.TableName, MaxIdentifierLength) ?? string.Empty,
            TargetTable = SafeMetadata(context.TargetTable, MaxIdentifierLength) ?? string.Empty,
            PipelineId = SafeMetadata(context.PipelineId, MaxIdentifierLength),
            ConfigVersion = SafeMetadata(context.ConfigVersion, MaxIdentifierLength),
            MappingHash = SafeMetadata(context.MappingHash, MaxIdentifierLength),
            SourceProviderId = SafeMetadata(context.SourceProviderId, MaxIdentifierLength),
            TargetProviderId = SafeMetadata(context.TargetProviderId, MaxIdentifierLength),
            CheckedAtUtc = checkedAt,
            Checks = cleanChecks,
            BlockedActions = blocked,
            AllowedActions = allowed,
            FormatVersion = 1
        };
    }

    /// <summary>
    /// Convert read-only target facts to independent check items for the requested operation.
    /// This method never touches the network. A missing probe capability is NotChecked (legacy
    /// compatibility), missing facts block mutating operations with Unknown, and read-only
    /// inspection/verification never acquires a write blocker from target readiness.
    /// </summary>
    public static IReadOnlyList<PreflightCheckItem> FromTargetReadiness(
        PreflightOperation operation,
        TargetReadinessFacts? facts,
        bool targetSupportsProbe)
    {
        if (!targetSupportsProbe)
        {
            return
            [
                TargetCheck(
                    "target_probe_not_supported",
                    PreflightCheckStatus.NotChecked,
                    blocksOperation: false,
                    evidenceSource: "target_probe_capability")
            ];
        }

        var readOnly = IsReadOnlyOperation(operation);
        if (facts is null)
        {
            return
            [
                TargetCheck(
                    "target_probe_unavailable",
                    PreflightCheckStatus.Unknown,
                    blocksOperation: !readOnly,
                    evidenceSource: "target_probe")
            ];
        }

        var evidenceSource = SafeEvidenceSource(facts.EvidenceSource, "target_probe");
        if (operation == PreflightOperation.CreateTarget)
        {
            return FromCreateTargetFacts(facts, evidenceSource);
        }

        var blocksMutation = !readOnly;
        var result = new List<PreflightCheckItem>();

        switch (facts.State)
        {
            case TargetReadinessState.Ready:
                result.Add(TargetCheck(
                    "target_ready",
                    PreflightCheckStatus.Satisfied,
                    blocksOperation: false,
                    evidenceSource: evidenceSource));
                AddWritePrivilegeChecks(result, facts, evidenceSource, blocksMutation);
                if (facts.PartitioningCompatible == false)
                {
                    result.Add(TargetCheck(
                        "target_partition_mismatch",
                        PreflightCheckStatus.Unsatisfied,
                        blocksOperation: blocksMutation,
                        evidenceSource: evidenceSource));
                }

                break;

            case TargetReadinessState.TableMissing:
                result.Add(TargetCheck(
                    "target_table_missing",
                    PreflightCheckStatus.Unsatisfied,
                    blocksOperation: blocksMutation,
                    evidenceSource: evidenceSource));
                break;

            case TargetReadinessState.SchemaMismatch:
                AddSchemaMismatches(result, facts, evidenceSource, blocksMutation);
                break;

            default:
                var (code, status) = ClassifyState(facts);
                result.Add(TargetCheck(code, status, blocksOperation: blocksMutation, evidenceSource: evidenceSource));
                break;
        }

        return result.ToArray();
    }

    private static IReadOnlyList<PreflightCheckItem> FromCreateTargetFacts(
        TargetReadinessFacts facts,
        string evidenceSource)
    {
        switch (facts.State)
        {
            case TargetReadinessState.TableMissing:
                if (facts.WritePrivilegeVerified == false)
                {
                    return
                    [
                        TargetCheck(
                            "target_permission_denied",
                            PreflightCheckStatus.Unsatisfied,
                            blocksOperation: true,
                            evidenceSource: evidenceSource)
                    ];
                }

                return
                [
                    TargetCheck(
                        "target_table_missing_creatable",
                        PreflightCheckStatus.Satisfied,
                        blocksOperation: false,
                        evidenceSource: evidenceSource)
                ];

            case TargetReadinessState.Ready:
            case TargetReadinessState.SchemaMismatch:
                return
                [
                    TargetCheck(
                        "target_table_already_exists",
                        PreflightCheckStatus.Unsatisfied,
                        blocksOperation: true,
                        evidenceSource: evidenceSource)
                ];

            default:
                var (code, status) = ClassifyState(facts);
                return [TargetCheck(code, status, blocksOperation: true, evidenceSource: evidenceSource)];
        }
    }

    private static void AddWritePrivilegeChecks(
        List<PreflightCheckItem> result,
        TargetReadinessFacts facts,
        string evidenceSource,
        bool blocksMutation)
    {
        if (facts.WritePrivilegeVerified is null)
        {
            // Metadata visibility is not a write-privilege verification. This is an explicit
            // Unknown warning on Ready facts; it is never promoted to a claim that writes work.
            result.Add(TargetCheck(
                "target_write_privilege_unknown",
                PreflightCheckStatus.Unknown,
                blocksOperation: false,
                evidenceSource: evidenceSource));
        }
        else if (facts.WritePrivilegeVerified == false)
        {
            result.Add(TargetCheck(
                "target_permission_denied",
                PreflightCheckStatus.Unsatisfied,
                blocksOperation: blocksMutation,
                evidenceSource: evidenceSource));
        }
    }

    private static void AddSchemaMismatches(
        List<PreflightCheckItem> result,
        TargetReadinessFacts facts,
        string evidenceSource,
        bool blocksMutation)
    {
        var missing = SanitizeColumns(facts.MissingColumns);
        if (missing.Count > 0)
        {
            result.Add(TargetCheck(
                "target_columns_missing",
                PreflightCheckStatus.Unsatisfied,
                blocksOperation: blocksMutation,
                evidenceSource: evidenceSource,
                affectedColumns: missing));
        }

        var sawPartitionMismatch = false;
        if (facts.SchemaMismatches is not null)
        {
            foreach (var mismatch in facts.SchemaMismatches)
            {
                if (mismatch is null)
                {
                    continue;
                }

                var code = NormalizeMismatchCode(mismatch.Code);
                sawPartitionMismatch |= string.Equals(code, "target_partition_mismatch", StringComparison.Ordinal);
                var column = SafeMetadata(mismatch.ColumnName, MaxColumnNameLength);
                IReadOnlyList<string> affected = column is null ? Array.Empty<string>() : new[] { column };
                result.Add(TargetCheck(
                    code,
                    PreflightCheckStatus.Unsatisfied,
                    blocksOperation: blocksMutation,
                    evidenceSource: evidenceSource,
                    affectedColumns: affected));
            }
        }

        if (facts.PartitioningCompatible == false && !sawPartitionMismatch)
        {
            result.Add(TargetCheck(
                "target_partition_mismatch",
                PreflightCheckStatus.Unsatisfied,
                blocksOperation: blocksMutation,
                evidenceSource: evidenceSource));
        }

        if (result.Count > 0)
        {
            return;
        }

        // SchemaMismatch is never allowed to become a clean Ready report merely because a
        // producer omitted both detail lists. Keep the most specific safe upstream code when it
        // is one of the known target reasons; otherwise use the generic schema blocker.
        var fallback = NormalizeFallbackCode(facts.Code);
        result.Add(TargetCheck(
            fallback,
            PreflightCheckStatus.Unsatisfied,
            blocksOperation: blocksMutation,
            evidenceSource: evidenceSource));
    }

    private static PreflightCheckItem TargetCheck(
        string code,
        PreflightCheckStatus status,
        bool blocksOperation,
        string evidenceSource,
        IReadOnlyList<string>? affectedColumns = null)
    {
        return new PreflightCheckItem
        {
            Code = code,
            Category = "target",
            Status = status,
            BlocksOperation = blocksOperation,
            EvidenceSource = evidenceSource,
            AffectedColumns = affectedColumns ?? [],
            NextStepCode = NextStepFor(code),
            Detail = DiagnosticEventRedactor.RedactSummary(code)
        };
    }

    private static (string Code, PreflightCheckStatus Status) ClassifyState(TargetReadinessFacts facts) => facts.State switch
    {
        TargetReadinessState.DatabaseMissing => ("target_database_missing", PreflightCheckStatus.Unsatisfied),
        TargetReadinessState.PermissionDenied => ("target_permission_denied", PreflightCheckStatus.Unsatisfied),
        TargetReadinessState.AuthenticationFailed => ("target_authentication_failed", PreflightCheckStatus.Unsatisfied),
        TargetReadinessState.ConnectionUnavailable => ("target_connection_unavailable", PreflightCheckStatus.Unsatisfied),
        TargetReadinessState.Timeout => ("target_probe_timeout", PreflightCheckStatus.Unknown),
        TargetReadinessState.MetadataUnavailable when string.Equals(
            SafeMachineToken(facts.Code, MaxCodeLength),
            "target_key_evidence_unavailable",
            StringComparison.Ordinal) => ("target_key_evidence_unavailable", PreflightCheckStatus.Unknown),
        TargetReadinessState.MetadataUnavailable => ("target_metadata_unavailable", PreflightCheckStatus.Unknown),
        TargetReadinessState.Unknown => ("target_probe_failed", PreflightCheckStatus.Unknown),
        _ => ("target_probe_failed", PreflightCheckStatus.Unknown)
    };

    private static string NormalizeMismatchCode(string? raw) => SafeMachineToken(raw, MaxCodeLength) switch
    {
        "target_column_type_incompatible" => "target_column_type_incompatible",
        "target_column_capacity_insufficient" => "target_column_capacity_insufficient",
        "target_column_nullability_mismatch" => "target_column_nullability_mismatch",
        "target_key_order_mismatch" => "target_key_order_mismatch",
        "target_partition_mismatch" => "target_partition_mismatch",
        _ => "target_schema_mismatch"
    };

    private static string NormalizeFallbackCode(string? raw)
    {
        var safe = SafeMachineToken(raw, MaxCodeLength);
        return safe switch
        {
            "target_columns_missing" or
            "target_column_type_incompatible" or
            "target_column_capacity_insufficient" or
            "target_column_nullability_mismatch" or
            "target_key_order_mismatch" or
            "target_partition_mismatch" => safe!,
            _ => "target_schema_mismatch"
        };
    }

    private static string NextStepFor(string code) => code switch
    {
        "target_ready" => "review_ready_target_evidence",
        "target_table_missing" => "create_missing_target_table",
        "target_table_missing_creatable" => "confirm_guarded_target_creation",
        "target_table_already_exists" => "do_not_modify_existing_target",
        "target_database_missing" => "create_or_select_target_database",
        "target_permission_denied" => "verify_target_access",
        "target_authentication_failed" => "verify_target_credentials",
        "target_connection_unavailable" => "verify_target_endpoint_and_network",
        "target_probe_timeout" => "retry_target_probe_or_check_timeouts",
        "target_key_evidence_unavailable" => "verify_target_keys",
        "target_metadata_unavailable" => "review_target_metadata_access",
        "target_probe_failed" => "review_target_probe_error",
        "target_probe_not_supported" => "upgrade_target_adapter_or_verify_manually",
        "target_probe_unavailable" => "run_target_readiness_probe",
        "target_write_privilege_unknown" => "verify_target_write_privilege",
        "target_columns_missing" => "align_target_columns",
        "target_column_type_incompatible" => "review_target_column_types",
        "target_column_capacity_insufficient" => "widen_target_columns_or_fix_mapping",
        "target_column_nullability_mismatch" => "review_target_nullability",
        "target_key_order_mismatch" => "review_target_key_columns",
        "target_partition_mismatch" => "review_target_partition_strategy",
        "target_schema_mismatch" => "review_target_schema",
        "creation_token_expired" => "refresh_describe_and_reconfirm_create_target",
        "creation_token_invalid" => "refresh_describe_and_reconfirm_create_target",
        "creation_token_replayed" => "refresh_describe_and_reconfirm_create_target",
        "creation_target_mismatch" => "refresh_describe_and_reconfirm_create_target",
        _ => "review_target_readiness"
    };

    private static PreflightVerdict ComputeVerdict(IReadOnlyList<PreflightCheckItem> checks)
    {
        if (checks.Any(check => check.BlocksOperation))
        {
            return PreflightVerdict.Blocked;
        }

        if (checks.Any(check =>
                check.Status == PreflightCheckStatus.Unknown &&
                s_criticalCategories.Contains(check.Category)))
        {
            return PreflightVerdict.NeedsVerification;
        }

        if (checks.Any(check => check.Status is PreflightCheckStatus.Unknown or PreflightCheckStatus.Unsatisfied))
        {
            return PreflightVerdict.AllowedWithWarnings;
        }

        return PreflightVerdict.Ready;
    }

    private static (IReadOnlyList<string> Allowed, IReadOnlyList<string> Blocked) ComputeActions(
        PreflightOperation operation,
        PreflightVerdict verdict,
        IReadOnlyList<PreflightCheckItem> checks)
    {
        var allowed = new List<string> { InspectReadOnlyAction, RecoveryVerifyAction };
        var blocked = new List<string>();
        var action = ActionFor(operation);

        if (IsReadOnlyOperation(operation))
        {
            AddUnique(allowed, action);
            return (allowed.ToArray(), blocked.ToArray());
        }

        var canRun = verdict is PreflightVerdict.Ready or PreflightVerdict.AllowedWithWarnings;
        if (operation == PreflightOperation.CreateTarget)
        {
            // A legacy target without a probe is NotChecked, which is non-blocking for general
            // reports but never sufficient to authorise creation. Only positively probed
            // TableMissing facts may make create_target an allowed action.
            canRun = canRun && checks.Any(check =>
                !check.BlocksOperation &&
                check.Status == PreflightCheckStatus.Satisfied &&
                string.Equals(check.Code, "target_table_missing_creatable", StringComparison.Ordinal));
        }

        if (canRun)
        {
            AddUnique(allowed, action);
        }
        else
        {
            AddUnique(blocked, action);
        }

        return (allowed.ToArray(), blocked.ToArray());
    }

    private static string ActionFor(PreflightOperation operation) => operation switch
    {
        PreflightOperation.SyncFull => "sync_full",
        PreflightOperation.SyncIncremental => "sync_incremental",
        PreflightOperation.ScheduledSync => "scheduled_sync",
        PreflightOperation.InspectReadOnly => InspectReadOnlyAction,
        PreflightOperation.InspectAutoHeal => "inspect_auto_heal",
        PreflightOperation.RebuildPartition => "rebuild_partition",
        PreflightOperation.RecoveryVerify => RecoveryVerifyAction,
        PreflightOperation.CreateTarget => "create_target",
        _ => "unknown_operation"
    };

    private static bool IsReadOnlyOperation(PreflightOperation operation) =>
        operation is PreflightOperation.InspectReadOnly or PreflightOperation.RecoveryVerify;

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.Ordinal))
        {
            list.Add(value);
        }
    }

    private static PreflightCheckItem SanitizeCheck(PreflightCheckItem check)
    {
        var code = SafeMachineToken(check.Code, MaxCodeLength) ?? "preflight_check_invalid";
        var category = SafeMachineToken(check.Category, MaxCategoryLength) ?? "unknown";
        var affected = new List<string>();
        if (check.AffectedColumns is not null)
        {
            foreach (var column in check.AffectedColumns)
            {
                var safe = SafeMetadata(column, MaxColumnNameLength);
                if (safe is not null)
                {
                    affected.Add(safe);
                }
            }
        }

        return new PreflightCheckItem
        {
            Code = code,
            Category = category,
            Status = check.Status,
            BlocksOperation = check.BlocksOperation,
            EvidenceSource = SafeMachineToken(check.EvidenceSource, MaxEvidenceSourceLength) ?? string.Empty,
            AffectedColumns = affected.ToArray(),
            NextStepCode = SafeMachineToken(check.NextStepCode, MaxNextStepLength),
            Detail = DiagnosticEventRedactor.RedactSummary(check.Detail)
        };
    }

    private static string SafeEvidenceSource(string? raw, string fallback) =>
        SafeMachineToken(raw, MaxEvidenceSourceLength) ?? fallback;

    private static IReadOnlyList<string> SanitizeColumns(IReadOnlyList<string>? columns)
    {
        if (columns is null || columns.Count == 0)
        {
            return [];
        }

        var result = new List<string>(columns.Count);
        foreach (var column in columns)
        {
            var safe = SafeMetadata(column, MaxColumnNameLength);
            if (safe is not null)
            {
                result.Add(safe);
            }
        }

        return result.ToArray();
    }

    /// <summary>A safe machine identifier starts with an ASCII letter and uses only [A-Za-z0-9_.-].</summary>
    private static string? SafeMachineToken(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.Length > maxLength || !char.IsAsciiLetter(value[0]))
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '.' && c != '-')
            {
                return null;
            }
        }

        return value;
    }

    /// <summary>
    /// Cleans and bounds a name-like field. Raw connection strings, URLs, key/value secrets
    /// and multi-part free text are dropped instead of being partially masked.
    /// </summary>
    private static string? SafeMetadata(string? raw, int maxLength)
    {
        var cleaned = DiagnosticEventRedactor.Clean(raw, maxLength);
        if (cleaned is null)
        {
            return null;
        }

        if (cleaned.Contains("://", StringComparison.Ordinal) ||
            cleaned.Contains('=') ||
            cleaned.Contains(';'))
        {
            return null;
        }

        return cleaned;
    }
}
