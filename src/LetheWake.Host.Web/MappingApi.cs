using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;

namespace LetheWake.Host.Web;

/// <summary>Wire request for mapping preview and save: the complete desired override list.</summary>
public sealed record MappingEditRequest
{
    public string? SchemaFingerprint { get; init; }
    public List<MappingOverride>? Overrides { get; init; }
}

/// <summary>One restricted target type option offered to the operator. There is no free-form SQL option.</summary>
public sealed record MappingTargetOption
{
    public required string Kind { get; init; }
    public required string Template { get; init; }
    public bool RequiresPrecision { get; init; }
    public bool RequiresScale { get; init; }
    public bool RequiresLength { get; init; }
    public int? PrecisionMin { get; init; }
    public int? PrecisionMax { get; init; }
    public int? ScaleMin { get; init; }
    public int? ScaleMax { get; init; }
    public int? LengthMin { get; init; }
    public int? LengthMax { get; init; }
}

/// <summary>A per-column validation or resolution problem; code-first and language neutral.</summary>
public sealed record MappingProblem
{
    public string? ColumnName { get; init; }
    public required string Code { get; init; }
    public string? Detail { get; init; }
    public string? SuggestionCode { get; init; }
}

public sealed record MappingCandidateView
{
    public required string TargetType { get; init; }
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public required string RuleSource { get; init; }
    public bool IsLossy { get; init; }
    public string? ReasonCode { get; init; }
    public string? Fingerprint { get; init; }
}

public sealed record MappingDecisionView
{
    public required string TargetType { get; init; }
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public required string RuleSource { get; init; }
    public bool IsLossy { get; init; }
    public string? ConfirmationReason { get; init; }
    public string? Fingerprint { get; init; }
    public string? TargetCanonicalType { get; init; }
}

public sealed record MappingColumnView
{
    public required string ColumnName { get; init; }
    public required string NativeType { get; init; }
    public required string CanonicalType { get; init; }
    public string? TargetCanonicalType { get; init; }
    public int? SourcePrecision { get; init; }
    public int? SourceScale { get; init; }
    public int? MaxLength { get; init; }
    public bool Nullable { get; init; }
    public bool IsPrimaryKey { get; init; }
    public required string Status { get; init; }
    public MappingCandidateView? Candidate { get; init; }
    public MappingDecisionView? Decision { get; init; }
    public string? RuleSource { get; init; }
    public bool? IsLossy { get; init; }
    public string? BlockerCode { get; init; }
    public string? SuggestionCode { get; init; }
    /// <summary>Specific machine code carried by an unconfirmed candidate (e.g. an unstated precision).</summary>
    public string? ReasonCode { get; init; }
    /// <summary>Operator supplied human reason of a Confirmed decision.</summary>
    public string? ConfirmationReason { get; init; }
    public string? DefaultTargetType { get; init; }
    public string? DefaultStatus { get; init; }
    public MappingOverride? CurrentOverride { get; init; }
    public MappingOverride? ProjectedOverride { get; init; }
    public bool Overridden { get; init; }
    public bool Changed { get; init; }
    public IReadOnlyList<MappingTargetOption> AllowedTargets { get; init; } = [];
}

public sealed record MappingBlockerView
{
    public required string ColumnName { get; init; }
    public required string Status { get; init; }
    public string? BlockerCode { get; init; }
    public string? SuggestionCode { get; init; }
    public string? ReasonCode { get; init; }
    public string? CandidateTargetType { get; init; }
}

/// <summary>
/// Read model returned by GET/preview/PUT. Preview and PUT add <c>changes</c>, <c>errors</c>,
/// <c>previousMappingHash</c> and <c>saved</c>; GET omits the save-only flags.
/// </summary>
public sealed record MappingStateView
{
    public required string TableName { get; init; }
    public string? PipelineId { get; init; }
    public required string ProjectName { get; init; }
    public string? SourceName { get; init; }
    public string? SourceSchema { get; init; }
    public string? SourceTable { get; init; }
    public string? TargetTable { get; init; }
    public required string SchemaFingerprint { get; init; }
    public required string ConfigVersion { get; init; }
    public required string CatalogVersion { get; init; }
    public bool CanEdit { get; init; }
    public int FormatVersion { get; init; }
    public string MappingHash { get; init; } = "";
    public bool IsDdlReady { get; init; }
    public string? DdlPreview { get; init; }
    public IReadOnlyList<MappingBlockerView> Blockers { get; init; } = [];
    public IReadOnlyList<MappingOverride> Overrides { get; init; } = [];
    public IReadOnlyList<MappingColumnView> Columns { get; init; } = [];
    /// <summary>Primary machine code when a 422 validation view is returned (null on success).</summary>
    public string? Error { get; init; }
    public string? Code { get; init; }
    public MappingImpactSummary? Impact { get; init; }
    public IReadOnlyList<MappingColumnChange>? Changes { get; init; }
    public IReadOnlyList<MappingProblem>? Errors { get; init; }
    public bool? Saved { get; init; }
    public string? PreviousMappingHash { get; init; }
}

public static partial class LetheWakeWebApp
{
    private static readonly MappingTargetOption[] s_mappingAllowedTargets =
    [
        new MappingTargetOption
        {
            Kind = "DECIMAL", Template = "DECIMAL(p, s)", RequiresPrecision = true, RequiresScale = true,
            PrecisionMin = 1, PrecisionMax = 38, ScaleMin = 0, ScaleMax = 38
        },
        new MappingTargetOption { Kind = "BIGINT", Template = "BIGINT" },
        new MappingTargetOption { Kind = "INT", Template = "INT" },
        new MappingTargetOption
        {
            Kind = "VARCHAR", Template = "VARCHAR(n)", RequiresLength = true, LengthMin = 1, LengthMax = 65533
        }
    ];

    /// <summary>
    /// Additive W3 mapping routes. GET/preview only read source metadata and local state; neither
    /// writes configuration, DDL, watermarks or audit records. PUT validates the source schema
    /// fingerprint and version preconditions, reuses the numeric resolver + whitelist DDL validator,
    /// then persists through the guarded ConfigDocumentStore atomic path.
    /// </summary>
    static partial void MapW3MappingApi(WebApiRegistrationContext ctx)
    {
        ctx.Endpoints.MapGet("/api/tables/{name}/mapping",
            (HttpContext http, string name, CancellationToken ct) => MappingReadAsync(ctx, http, name, ct));
        ctx.Endpoints.MapPost("/api/tables/{name}/mapping/preview",
            (HttpContext http, string name, MappingEditRequest request, CancellationToken ct) =>
                MappingPreviewAsync(ctx, http, name, request, ct));
        ctx.Endpoints.MapPut("/api/tables/{name}/mapping",
            (HttpContext http, string name, MappingEditRequest request, CancellationToken ct) =>
                MappingSaveAsync(ctx, http, name, request, ct));
    }

    // ---------------------------------------------------------------- HTTP endpoints

    private static async Task<IResult> MappingReadAsync(WebApiRegistrationContext ctx, HttpContext http,
        string name, CancellationToken ct)
    {
        var snapshot = ctx.RequestSnapshot(http);
        var cfg = snapshot.Config;
        var language = MappingLanguage(http, cfg);
        var table = FindMappingTable(cfg, name);
        if (table is null)
        {
            return MappingError(404, "table_not_found", language, name,
                new Dictionary<string, object?> { ["tableName"] = name });
        }

        TableSchema schema;
        try
        {
            schema = await ctx.Engine.DescribeTableAsync(cfg, table, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MappingDescribeFailure(cfg, table, ex, language);
        }

        var persisted = table.MappingOverrides ?? [];
        var display = MappingDisplayOverrides(schema, persisted);
        var impact = await MappingImpactSafeAsync(ctx.StateStore, cfg, table, persisted, persisted, ct);
        var built = BuildMappingState(ctx, snapshot, cfg, table, schema, persisted, display.Valid, persisted,
            snapshot.Version, impact, previousMappingHash: null, saved: null, extraProblems: display.Problems, ct: ct);
        return Results.Ok(built.View);
    }

    private static async Task<IResult> MappingPreviewAsync(WebApiRegistrationContext ctx, HttpContext http,
        string name, MappingEditRequest request, CancellationToken ct)
    {
        var snapshot = ctx.RequestSnapshot(http);
        var cfg = snapshot.Config;
        var language = MappingLanguage(http, cfg);
        var table = FindMappingTable(cfg, name);
        if (table is null)
        {
            return MappingError(404, "table_not_found", language, name,
                new Dictionary<string, object?> { ["tableName"] = name });
        }

        TableSchema schema;
        try
        {
            schema = await ctx.Engine.DescribeTableAsync(cfg, table, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MappingDescribeFailure(cfg, table, ex, language);
        }

        if (!string.Equals(request.SchemaFingerprint, schema.Fingerprint, StringComparison.Ordinal))
        {
            return MappingSchemaMismatch(language, snapshot.Version, ctx.Registry.CatalogVersion, schema,
                request.SchemaFingerprint);
        }

        var persisted = table.MappingOverrides ?? [];
        var validation = ValidateMappingOverrides(schema, request.Overrides, forSave: false, ct);
        var impact = await MappingImpactSafeAsync(ctx.StateStore, cfg, table, persisted, validation.Normalized, ct);
        var built = BuildMappingState(ctx, snapshot, cfg, table, schema, persisted, validation.Normalized, persisted,
            snapshot.Version, impact, previousMappingHash: null, saved: null, extraProblems: validation.Errors, ct: ct);

        if ((built.View.Errors?.Count ?? 0) > 0)
        {
            return Results.Json(built.View, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        return Results.Ok(built.View);
    }

    private static async Task<IResult> MappingSaveAsync(WebApiRegistrationContext ctx, HttpContext http,
        string name, MappingEditRequest request, CancellationToken ct)
    {
        // Unified local-write protection runs before any snapshot read, validation or write.
        if (!LocalWriteGuard.Allows(http))
        {
            return LocalWriteGuard.Forbidden(http);
        }

        var snapshot = ctx.RequestSnapshot(http);
        var cfg = snapshot.Config;
        var language = MappingLanguage(http, cfg);
        if (!ctx.EnableV2Edit || !ctx.ConfigStore.IsWritable)
        {
            return MappingError(403, "editing_disabled", language, "mapping_editing_disabled",
                new Dictionary<string, object?> { ["tableName"] = name });
        }

        var table = FindMappingTable(cfg, name);
        if (table is null)
        {
            return MappingError(404, "table_not_found", language, name,
                new Dictionary<string, object?> { ["tableName"] = name });
        }

        if (MappingIsBusy(ctx))
        {
            return MappingError(409, "target_busy", language, "a_task_is_running",
                new Dictionary<string, object?> { ["tableName"] = table.Name });
        }

        if (cfg.DocumentV2 is not null && ctx.Registry is ICatalogStatus { RestartRequired: true })
        {
            return MappingError(409, "plugin_restart_required", language,
                extra: new Dictionary<string, object?> { ["tableName"] = table.Name });
        }

        var expectedVersion = NormalizeIfMatch(http.Request.Headers.IfMatch.ToString());
        var catalogHeader = http.Request.Headers["X-Catalog-Version"].ToString();
        var versions = new Dictionary<string, object?>
        {
            ["tableName"] = table.Name,
            ["configVersion"] = snapshot.Version,
            ["catalogVersion"] = ctx.Registry.CatalogVersion
        };
        if (string.IsNullOrEmpty(expectedVersion))
        {
            return MappingError(428, "config_version_conflict", language, "precondition_required", versions);
        }

        if (string.IsNullOrEmpty(catalogHeader))
        {
            return MappingError(428, "catalog_version_conflict", language, "precondition_required", versions);
        }

        if (!string.Equals(expectedVersion, snapshot.Version, StringComparison.Ordinal))
        {
            return MappingVersionConflict(409, "config_version_conflict", language, snapshot.Version,
                ctx.Registry.CatalogVersion, expectedVersion, catalogHeader, table.Name);
        }

        if (!string.Equals(catalogHeader, ctx.Registry.CatalogVersion, StringComparison.Ordinal))
        {
            return MappingVersionConflict(409, "catalog_version_conflict", language, snapshot.Version,
                ctx.Registry.CatalogVersion, expectedVersion, catalogHeader, table.Name);
        }

        TableSchema schema;
        try
        {
            schema = await ctx.Engine.DescribeTableAsync(cfg, table, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MappingDescribeFailure(cfg, table, ex, language);
        }

        if (!string.Equals(request.SchemaFingerprint, schema.Fingerprint, StringComparison.Ordinal))
        {
            return MappingSchemaMismatch(language, snapshot.Version, ctx.Registry.CatalogVersion, schema,
                request.SchemaFingerprint);
        }

        var persisted = table.MappingOverrides ?? [];
        var validation = ValidateMappingOverrides(schema, request.Overrides, forSave: true, ct);
        if (validation.Errors.Count > 0)
        {
            // 422 keeps the full column detail; the browser keeps its own draft untouched.
            var impact = await MappingImpactSafeAsync(ctx.StateStore, cfg, table, persisted,
                validation.Normalized, ct);
            var rejected = BuildMappingState(ctx, snapshot, cfg, table, schema, persisted, validation.Normalized,
                persisted, snapshot.Version, impact, previousMappingHash: null, saved: null,
                extraProblems: validation.Errors, ct: ct, forceNotReady: true);
            return Results.Json(rejected.View, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var outcome = await ctx.ConfigStore.SaveMappingAsync(table.Name, expectedVersion, validation.Normalized, ct);
            var impact = await MappingImpactSafeAsync(ctx.StateStore, cfg, table, persisted, outcome.Overrides, ct);
            var previousHash = TryPlan(cfg, table with { MappingOverrides = persisted.ToList() })?.MappingHash;
            var built = BuildMappingState(ctx, snapshot, cfg, table, schema, outcome.Overrides, outcome.Overrides,
                persisted, outcome.ConfigVersion, impact, previousMappingHash: previousHash, saved: true,
            extraProblems: [], ct: ct);
            return Results.Ok(built.View);
        }
        catch (KeyNotFoundException)
        {
            return MappingError(404, "table_not_found", language, table.Name,
                new Dictionary<string, object?> { ["tableName"] = table.Name });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex) when (IsMappingWriteConflict(ex.Message))
        {
            return MappingSaveConflict(ctx, cfg, table, ex.Message, language);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return MappingError(409, "mapping_save_failed", language, TrimDetail(SafeErrorMessage(cfg, ex)),
                new Dictionary<string, object?>
                {
                    ["tableName"] = table.Name,
                    ["configVersion"] = ctx.ConfigStore.Snapshot.Version,
                    ["catalogVersion"] = ctx.Registry.CatalogVersion
                });
        }
    }

    // ---------------------------------------------------------------- HTTP helpers

    private static TableSyncConfig? FindMappingTable(LetheWakeConfig cfg, string name) =>
        cfg.Tables.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static AppLanguage MappingLanguage(HttpContext http, LetheWakeConfig cfg)
    {
        var requested = http.Request.Query["lang"].ToString();
        return Messages.Resolve(string.IsNullOrWhiteSpace(requested) ? null : requested, cfg.Language);
    }

    private static bool MappingIsBusy(WebApiRegistrationContext ctx) =>
        ctx.ConfigStore.Workspace?.IsManagedRunning == true ||
        ctx.TaskManager.ListRecent(100).Any(t => string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeIfMatch(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..].Trim();
        }

        return value.Trim('"');
    }

    private static bool IsMappingWriteConflict(string message) =>
        message is "target_busy" or "external_daemon_running" or "mapping_has_unfinished_work"
            or "durable_state_required" or "config_v2_required" or "plugin_restart_required"
            or "config_version_conflict" or "config_disk_changed" or "config_version_mismatch";

    private static string TrimDetail(string detail) =>
        detail.Length <= 600 ? detail : detail[..600];

    private static IResult MappingError(int status, string code, AppLanguage language, string? detail = null,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["error"] = code,
            ["code"] = code,
            ["detail"] = detail,
            ["messageKey"] = "w3.mapping.error.generic"
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                payload[key] = value;
            }
        }

        return Results.Json(payload, statusCode: status);
    }

    private static IResult MappingVersionConflict(int status, string code, AppLanguage language,
        string currentConfig, string currentCatalog, string? requestedConfig, string? requestedCatalog,
        string tableName) =>
        MappingError(status, code, language, "version_precondition_failed",
            new Dictionary<string, object?>
            {
                ["tableName"] = tableName,
                ["configVersion"] = currentConfig,
                ["catalogVersion"] = currentCatalog,
                ["requestedConfigVersion"] = requestedConfig,
                ["requestedCatalogVersion"] = requestedCatalog
            });

    private static IResult MappingSchemaMismatch(AppLanguage language, string configVersion, string catalogVersion,
        TableSchema schema, string? requestedFingerprint) =>
        MappingError(409, "mapping_schema_mismatch", language, "schema_fingerprint_changed",
            new Dictionary<string, object?>
            {
                ["schemaFingerprint"] = schema.Fingerprint,
                ["requestedSchemaFingerprint"] = requestedFingerprint,
                ["configVersion"] = configVersion,
                ["catalogVersion"] = catalogVersion,
                ["columnNames"] = schema.Columns.Select(c => c.Name).ToArray()
            });

    private static IResult MappingDescribeFailure(LetheWakeConfig cfg, TableSyncConfig table, Exception ex,
        AppLanguage language)
    {
        var detail = TrimDetail(SafeErrorMessage(cfg, ex));
        return MappingError(409, "mapping_describe_failed", language, detail,
            new Dictionary<string, object?>
            {
                ["tableName"] = table.Name,
                ["failureCode"] = FailureCode(ex.Message)
            });
    }

    private static IResult MappingSaveConflict(WebApiRegistrationContext ctx, LetheWakeConfig cfg,
        TableSyncConfig table, string message, AppLanguage language)
    {
        var current = ctx.ConfigStore.Snapshot;
        var code = message switch
        {
            "config_disk_changed" or "config_version_conflict" or "config_version_mismatch" => "config_version_conflict",
            _ => message
        };
        var extra = new Dictionary<string, object?>
        {
            ["tableName"] = table.Name,
            ["configVersion"] = current.Version,
            ["catalogVersion"] = ctx.Registry.CatalogVersion,
            ["writeConflict"] = message
        };
        if (code == "mapping_has_unfinished_work")
        {
            // Explain the protection without disclosing any batch payload or credential.
            extra["impact"] = new MappingImpactSummary
            {
                WarningCode = "mapping_has_unfinished_work"
            };
        }

        return MappingError(409, code, language, null, extra);
    }

    // ---------------------------------------------------------------- resolution / projection

    private static IReadOnlyList<MappingOverride> MappingOverridesOrEmpty(TableSyncConfig table) =>
        table.MappingOverrides ?? [];

    private static (List<MappingOverride> Valid, List<MappingProblem> Problems) MappingDisplayOverrides(
        TableSchema schema, IReadOnlyList<MappingOverride> overrides)
    {
        var names = schema.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var valid = new List<MappingOverride>();
        var problems = new List<MappingProblem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in overrides)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn) || !names.Contains(item.SourceColumn))
            {
                problems.Add(MappingProblemOf(item?.SourceColumn, MappingResolutionCodes.UnknownOverrideColumn,
                    "override_column_not_in_schema"));
                continue;
            }

            if (!seen.Add(item.SourceColumn))
            {
                // The resolver itself blocks a column with duplicate overrides; keep both entries so the
                // column is reported as Blocked rather than silently dropping one of the operator's rows.
                valid.Add(item);
                continue;
            }

            valid.Add(item);
        }

        return (valid, problems);
    }

    private static MappingResolutionReport ResolveMappingReport(TableSchema schema,
        IReadOnlyList<MappingOverride>? overrides, CancellationToken ct) =>
        NumericMappingDecisionResolver.Default.Resolve(schema, overrides, ct);

    private static MappingResolutionReport ResolveMappingReportOrEmpty(TableSchema schema,
        IReadOnlyList<MappingOverride> overrides, CancellationToken ct)
    {
        if (overrides.Count == 0)
        {
            return NumericMappingDecisionResolver.Default.Resolve(schema, null, ct);
        }

        return NumericMappingDecisionResolver.Default.Resolve(schema, overrides, ct);
    }

    private static MappingProblem MappingProblemOf(string? columnName, string code, string? detail = null,
        string? suggestion = null) =>
        new() { ColumnName = columnName, Code = code, Detail = detail, SuggestionCode = suggestion };

    private static string FirstMappingCode(string message)
    {
        var code = message.Split(':', 2)[0].Trim();
        return code.Length == 0 ? MappingResolutionCodes.InvalidDecision : code;
    }

    /// <summary>
    /// Strict validation of one requested override list. Shape/whitelist problems are rejected in
    /// both modes. Save mode additionally requires every override to resolve to an explicitly
    /// Confirmed decision with a non-blank reason, including every lossy target (IsLossy == true).
    /// Preview mode accepts unconfirmed candidates so the browser can see them as remaining blockers.
    /// </summary>
    private static MappingValidationResult ValidateMappingOverrides(TableSchema schema,
        IReadOnlyList<MappingOverride>? requested, bool forSave, CancellationToken ct)
    {
        var errors = new List<MappingProblem>();
        var normalized = new List<MappingOverride>();
        if (requested is null)
        {
            return new MappingValidationResult(normalized, errors);
        }

        var columns = schema.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var raw in requested)
        {
            index++;
            if (raw is null)
            {
                errors.Add(MappingProblemOf(null, MappingResolutionCodes.InvalidCandidate,
                    $"override #{index} is null"));
                continue;
            }

            var columnName = raw.SourceColumn;
            if (string.IsNullOrWhiteSpace(columnName) || !columns.TryGetValue(columnName, out var column))
            {
                errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.UnknownOverrideColumn,
                    "override_column_not_in_schema"));
                continue;
            }

            if (!seen.Add(columnName))
            {
                errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.DuplicateColumn,
                    "duplicate_override_for_column"));
                continue;
            }

            if (raw.FormatVersion != 1)
            {
                errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidCandidate,
                    "unsupported_override_format_version"));
                continue;
            }

            var reason = string.IsNullOrWhiteSpace(raw.Reason) ? null : raw.Reason.Trim();
            if (reason is { Length: > 1000 })
            {
                errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidCandidate,
                    "confirmation_reason_too_long"));
                continue;
            }

            var candidate = raw with { SourceColumn = column.Name, Reason = reason };
            if (!string.IsNullOrWhiteSpace(candidate.TargetType))
            {
                if (!DorisTargetTypes.TryParse(candidate.TargetType, out var parsedTarget))
                {
                    // Anything outside the closed DorisTargetTypes grammar (including arbitrary SQL
                    // fragments) is rejected here and never becomes DDL text.
                    errors.Add(MappingProblemOf(columnName, NumericMappingCodes.InvalidTargetType,
                        "target_type_not_in_whitelist"));
                    continue;
                }

                if (parsedTarget.Kind == DorisTargetKind.Decimal)
                {
                    if (candidate.Precision is not null || candidate.Scale is not null)
                    {
                        if (candidate.Precision != parsedTarget.Precision ||
                            candidate.Scale != parsedTarget.Scale)
                        {
                            errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidCandidate,
                                "override_dimensions_must_match_target_type"));
                            continue;
                        }
                    }
                }
                else if (candidate.Precision is not null || candidate.Scale is not null)
                {
                    errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidCandidate,
                        "override_dimensions_must_be_empty_for_non_decimal_target"));
                    continue;
                }

                candidate = candidate with { TargetType = parsedTarget.Text };
            }
            else
            {
                if (candidate.Precision is not null || candidate.Scale is not null)
                {
                    if (candidate.Precision is null || candidate.Scale is null ||
                        candidate.Precision is < 1 or > 38 || candidate.Scale is < 0 or > 38 ||
                        candidate.Scale > candidate.Precision)
                    {
                        errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidCandidate,
                            "invalid_decimal_dimensions"));
                        continue;
                    }

                    candidate = candidate with
                    {
                        TargetType = $"DECIMAL({candidate.Precision.Value}, {candidate.Scale.Value})"
                    };
                }
                else
                {
                    errors.Add(MappingProblemOf(columnName, NumericMappingCodes.MissingOverrideTarget,
                        "override_requires_target_or_dimensions"));
                    continue;
                }
            }

            if (forSave)
            {
                DorisTargetTypes.TryParse(candidate.TargetType, out var typed);
                var lossless = NumericMappingDecisionResolver.LosslessDefaultTarget(column);
                var lossyTarget = lossless is null ||
                    !string.Equals(DorisTargetTypes.Key(lossless), typed.Key, StringComparison.Ordinal);
                if (lossyTarget && (!candidate.Confirmed || candidate.Reason is null))
                {
                    errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.ConfirmationRequired,
                        "lossy_override_requires_confirmed_and_reason", "confirm_explicit_lossy_mapping"));
                    continue;
                }

                if (candidate.Confirmed && candidate.Reason is null)
                {
                    errors.Add(MappingProblemOf(columnName, NumericMappingCodes.ConfirmationReasonRequired,
                        "confirmation_reason_required"));
                    continue;
                }

                if (!candidate.Confirmed)
                {
                    errors.Add(MappingProblemOf(columnName, NumericMappingCodes.OverrideNotConfirmed,
                        "override_not_confirmed", "confirm_explicit_mapping"));
                    continue;
                }
            }

            var one = new TableSchema(schema.SchemaName, schema.TableName, [column], schema.Fingerprint);
            MappingResolution oneResolution;
            try
            {
                var oneReport = NumericMappingDecisionResolver.Default.Resolve(one, [candidate], ct);
                oneResolution = oneReport.Columns[0];
            }
            catch (ArgumentException ex)
            {
                errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidCandidate, ex.Message));
                continue;
            }

            if (oneResolution.Status == MappingResolutionStatus.Blocked)
            {
                errors.Add(MappingProblemOf(columnName,
                    oneResolution.BlockerCode ?? MappingResolutionCodes.InvalidCandidate,
                    "override_resolution_blocked", oneResolution.SuggestionCode));
                continue;
            }

            if (oneResolution.Status == MappingResolutionStatus.Decided)
            {
                var decision = oneResolution.Decision;
                if (decision is null)
                {
                    errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.InvalidDecision,
                        "decided_without_decision"));
                    continue;
                }

                if (decision.IsLossy && (!candidate.Confirmed || candidate.Reason is null))
                {
                    errors.Add(MappingProblemOf(columnName, MappingResolutionCodes.ConfirmationRequired,
                        "lossy_mapping_requires_confirmed_and_reason"));
                    continue;
                }

                try
                {
                    // The DDL whitelist boundary is exercised for every individual decision before
                    // any override is persisted or shown as saveable.
                    var normalizedDecision = DdlTypeValidator.ValidateAndNormalize(one, [decision]);
                    candidate = candidate with { TargetType = normalizedDecision[0].TargetType };
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(MappingProblemOf(columnName, FirstMappingCode(ex.Message), ex.Message));
                    continue;
                }
            }
            else if (forSave)
            {
                var code = oneResolution.Candidate?.ConfirmationReason ?? oneResolution.SuggestionCode ??
                    MappingResolutionCodes.ConfirmationRequired;
                errors.Add(MappingProblemOf(columnName, code, "override_is_not_confirmed",
                    oneResolution.SuggestionCode));
                continue;
            }

            normalized.Add(candidate);
        }

        normalized.Sort((a, b) => StringComparer.Ordinal.Compare(a.SourceColumn, b.SourceColumn));
        return new MappingValidationResult(normalized, errors);
    }

    private sealed record MappingValidationResult(List<MappingOverride> Normalized, List<MappingProblem> Errors);

    // ---------------------------------------------------------------- view construction

    private sealed record MappingBuildResult(MappingStateView View, List<MappingProblem> Problems);

    private static MappingBuildResult BuildMappingState(WebApiRegistrationContext ctx, HostConfiguration snapshot,
        LetheWakeConfig cfg, TableSyncConfig table, TableSchema schema,
        IReadOnlyList<MappingOverride> persistedOverrides, IReadOnlyList<MappingOverride> projectedOverrides,
        IReadOnlyList<MappingOverride> changeBaselineOverrides, string configVersion, MappingImpactSummary? impact,
        string? previousMappingHash, bool? saved, IReadOnlyList<MappingProblem> extraProblems, CancellationToken ct,
        bool forceNotReady = false)
    {
        var problems = new List<MappingProblem>(extraProblems);
        var defaultReport = ResolveMappingReportOrEmpty(schema, [], ct);

        MappingResolutionReport baselineReport;
        if (changeBaselineOverrides.Count == 0)
        {
            baselineReport = defaultReport;
        }
        else
        {
            try
            {
                baselineReport = ResolveMappingReportOrEmpty(schema, changeBaselineOverrides, ct);
            }
            catch (ArgumentException)
            {
                baselineReport = defaultReport;
            }
        }

        var projectedReport = ResolveMappingReportOrEmpty(schema, projectedOverrides, ct);
        var ready = !forceNotReady && MappingResolutionRules.IsDdlReady(schema, projectedReport);
        string? ddl = null;
        if (ready && problems.Count == 0)
        {
            try
            {
                var projectedTable = table with { MappingOverrides = projectedOverrides.ToList() };
                ddl = DorisSqlWriter.WriteCreateTableDdl(cfg.Doris.Database, projectedTable, schema, projectedReport);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                ready = false;
                problems.Add(MappingProblemOf(null, FirstMappingCode(ex.Message), TrimDetail(ex.Message)));
            }
        }

        var columns = BuildMappingColumns(schema, projectedReport, defaultReport, baselineReport,
            persistedOverrides, projectedOverrides);
        var blockers = BuildMappingBlockers(schema, projectedReport);
        var changes = BuildMappingChanges(schema, baselineReport, projectedReport, persistedOverrides,
            projectedOverrides);
        TablePlan? projectedPlan = null;
        try
        {
            projectedPlan = TablePlan.Create(cfg, table with { MappingOverrides = projectedOverrides.ToList() });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            projectedPlan = null;
        }

        var view = new MappingStateView
        {
            TableName = table.Name,
            PipelineId = string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId,
            ProjectName = cfg.ProjectName,
            SourceName = table.SourceName,
            SourceSchema = table.SourceSchema,
            SourceTable = table.SourceTable,
            TargetTable = table.TargetTable,
            SchemaFingerprint = schema.Fingerprint,
            ConfigVersion = configVersion,
            CatalogVersion = ctx.Registry.CatalogVersion,
            CanEdit = ctx.EnableV2Edit && ctx.ConfigStore.IsWritable,
            FormatVersion = cfg.DocumentV2 is null ? 1 : 2,
            MappingHash = projectedPlan?.MappingHash ?? string.Empty,
            IsDdlReady = ready && problems.Count == 0,
            DdlPreview = problems.Count == 0 ? ddl : null,
            Blockers = blockers,
            Overrides = projectedOverrides,
            Columns = columns,
            Error = problems.Count > 0 ? problems[0].Code : null,
            Code = problems.Count > 0 ? problems[0].Code : null,
            Impact = impact,
            Changes = changes,
            Errors = problems.Count > 0 ? problems : null,
            Saved = saved,
            PreviousMappingHash = previousMappingHash
        };
        return new MappingBuildResult(view, problems);
    }

    private static List<MappingColumnView> BuildMappingColumns(TableSchema schema, MappingResolutionReport report,
        MappingResolutionReport defaultReport, MappingResolutionReport baselineReport,
        IReadOnlyList<MappingOverride> currentOverrides, IReadOnlyList<MappingOverride> projectedOverrides)
    {
        var currentByColumn = IndexMappingOverrides(currentOverrides);
        var projectedByColumn = IndexMappingOverrides(projectedOverrides);
        var columns = new List<MappingColumnView>(schema.Columns.Count);
        for (var i = 0; i < schema.Columns.Count; i++)
        {
            var column = schema.Columns[i];
            var resolution = report.Columns[i];
            var defaultResolution = defaultReport.Columns[i];
            var baselineResolution = baselineReport.Columns[i];
            currentByColumn.TryGetValue(column.Name, out var currentOverride);
            projectedByColumn.TryGetValue(column.Name, out var projectedOverride);
            var changed = MappingColumnChanged(baselineResolution, resolution, currentOverride, projectedOverride);
            columns.Add(BuildMappingColumn(column, resolution, defaultResolution, currentOverride, projectedOverride,
                changed));
        }

        return columns;
    }

    private static MappingColumnView BuildMappingColumn(ColumnSchema column, MappingResolution resolution,
        MappingResolution defaultResolution, MappingOverride? currentOverride, MappingOverride? projectedOverride,
        bool changed)
    {
        var decision = resolution.Decision;
        var candidate = resolution.Candidate;
        var defaultDecision = defaultResolution.Decision;
        var defaultCandidate = defaultResolution.Candidate;
        return new MappingColumnView
        {
            ColumnName = column.Name,
            NativeType = column.NativeType,
            CanonicalType = column.CanonicalType.ToString(),
            TargetCanonicalType = decision?.TargetCanonicalType?.ToString(),
            SourcePrecision = column.Precision,
            SourceScale = column.Scale,
            MaxLength = column.MaxLength,
            Nullable = column.Nullable,
            IsPrimaryKey = column.IsPrimaryKey,
            Status = MappingStatusText(resolution.Status),
            Candidate = candidate is null
                ? null
                : new MappingCandidateView
                {
                    TargetType = candidate.TargetType,
                    Precision = candidate.Precision,
                    Scale = candidate.Scale,
                    RuleSource = candidate.RuleSource.ToString(),
                    IsLossy = candidate.IsLossy,
                    ReasonCode = candidate.ConfirmationReason,
                    Fingerprint = candidate.Fingerprint
                },
            Decision = decision is null
                ? null
                : new MappingDecisionView
                {
                    TargetType = decision.TargetType,
                    Precision = decision.Precision,
                    Scale = decision.Scale,
                    RuleSource = decision.RuleSource.ToString(),
                    IsLossy = decision.IsLossy,
                    ConfirmationReason = decision.ConfirmationReason,
                    Fingerprint = decision.Fingerprint,
                    TargetCanonicalType = decision.TargetCanonicalType?.ToString()
                },
            RuleSource = decision?.RuleSource.ToString() ?? candidate?.RuleSource.ToString(),
            IsLossy = decision?.IsLossy ?? candidate?.IsLossy,
            BlockerCode = resolution.BlockerCode,
            SuggestionCode = resolution.SuggestionCode,
            ReasonCode = candidate?.ConfirmationReason,
            ConfirmationReason = decision?.ConfirmationReason,
            DefaultTargetType = defaultDecision?.TargetType ?? defaultCandidate?.TargetType,
            DefaultStatus = MappingStatusText(defaultResolution.Status),
            CurrentOverride = currentOverride,
            ProjectedOverride = projectedOverride,
            Overridden = projectedOverride is not null,
            Changed = changed,
            AllowedTargets = s_mappingAllowedTargets
        };
    }

    private static Dictionary<string, MappingOverride> IndexMappingOverrides(
        IReadOnlyList<MappingOverride> overrides)
    {
        var map = new Dictionary<string, MappingOverride>(StringComparer.Ordinal);
        foreach (var item in overrides)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn))
            {
                continue;
            }

            map.TryAdd(item.SourceColumn, item);
        }

        return map;
    }

    private static string MappingStatusText(MappingResolutionStatus? status) => status switch
    {
        MappingResolutionStatus.Decided => nameof(MappingResolutionStatus.Decided),
        MappingResolutionStatus.NeedsConfirmation => nameof(MappingResolutionStatus.NeedsConfirmation),
        _ => nameof(MappingResolutionStatus.Blocked)
    };

    private static string? EffectiveMappingTarget(MappingResolution resolution) =>
        resolution.Decision?.TargetType ?? resolution.Candidate?.TargetType;

    private static bool MappingColumnChanged(MappingResolution before, MappingResolution after,
        MappingOverride? beforeOverride, MappingOverride? afterOverride)
    {
        if (!string.Equals(EffectiveMappingTarget(before), EffectiveMappingTarget(after), StringComparison.Ordinal))
        {
            return true;
        }

        if (before.Status != after.Status)
        {
            return true;
        }

        if ((before.Decision?.RuleSource ?? before.Candidate?.RuleSource) !=
            (after.Decision?.RuleSource ?? after.Candidate?.RuleSource))
        {
            return true;
        }

        if ((before.Decision?.IsLossy ?? before.Candidate?.IsLossy) !=
            (after.Decision?.IsLossy ?? after.Candidate?.IsLossy))
        {
            return true;
        }

        if (!string.Equals(before.Decision?.ConfirmationReason ?? before.Candidate?.ConfirmationReason,
                after.Decision?.ConfirmationReason ?? after.Candidate?.ConfirmationReason, StringComparison.Ordinal))
        {
            return true;
        }

        return !Equals(beforeOverride, afterOverride);
    }

    private static List<MappingColumnChange> BuildMappingChanges(TableSchema schema,
        MappingResolutionReport before, MappingResolutionReport after,
        IReadOnlyList<MappingOverride> currentOverrides, IReadOnlyList<MappingOverride> projectedOverrides)
    {
        var currentByColumn = IndexMappingOverrides(currentOverrides);
        var projectedByColumn = IndexMappingOverrides(projectedOverrides);
        var changes = new List<MappingColumnChange>();
        if (before.Columns.Count != schema.Columns.Count || after.Columns.Count != schema.Columns.Count)
        {
            return changes;
        }

        for (var i = 0; i < schema.Columns.Count; i++)
        {
            var name = schema.Columns[i].Name;
            currentByColumn.TryGetValue(name, out var currentOverride);
            projectedByColumn.TryGetValue(name, out var projectedOverride);
            var oldResolution = before.Columns[i];
            var newResolution = after.Columns[i];
            if (!MappingColumnChanged(oldResolution, newResolution, currentOverride, projectedOverride))
            {
                continue;
            }

            var oldTarget = EffectiveMappingTarget(oldResolution);
            var newTarget = EffectiveMappingTarget(newResolution);
            var (oldPrecision, oldScale) = MappingTargetDimensions(oldTarget, currentOverride);
            var (newPrecision, newScale) = MappingTargetDimensions(newTarget, projectedOverride);
            changes.Add(new MappingColumnChange
            {
                SourceColumn = name,
                CurrentTargetType = oldTarget,
                ProjectedTargetType = newTarget,
                CurrentPrecision = oldPrecision,
                ProjectedPrecision = newPrecision,
                CurrentScale = oldScale,
                ProjectedScale = newScale,
                CurrentConfirmed = currentOverride?.Confirmed ??
                    oldResolution.Decision?.RuleSource == MappingRuleSource.Confirmed,
                ProjectedConfirmed = projectedOverride?.Confirmed ??
                    newResolution.Decision?.RuleSource == MappingRuleSource.Confirmed,
                CurrentRuleSource = oldResolution.Decision?.RuleSource ?? oldResolution.Candidate?.RuleSource,
                ProjectedRuleSource = newResolution.Decision?.RuleSource ?? newResolution.Candidate?.RuleSource,
                IsLossy = newResolution.Decision?.IsLossy ?? newResolution.Candidate?.IsLossy,
                WarningCode = newResolution.Status switch
                {
                    MappingResolutionStatus.NeedsConfirmation => "mapping_requires_confirmation",
                    MappingResolutionStatus.Blocked => "mapping_blocked",
                    _ => null
                },
                BlockerCode = newResolution.Status == MappingResolutionStatus.Blocked
                    ? newResolution.BlockerCode
                    : newResolution.Status == MappingResolutionStatus.NeedsConfirmation
                        ? newResolution.Candidate?.ConfirmationReason ?? newResolution.SuggestionCode
                        : null
            });
        }

        return changes;
    }

    private static (int? Precision, int? Scale) MappingTargetDimensions(string? targetText, MappingOverride? item)
    {
        if (item is not null && (item.Precision is not null || item.Scale is not null))
        {
            return (item.Precision, item.Scale);
        }

        if (targetText is not null && DorisTargetTypes.TryParse(targetText, out var target) &&
            target.Kind == DorisTargetKind.Decimal)
        {
            return (target.Precision, target.Scale);
        }

        return (null, null);
    }

    private static List<MappingBlockerView> BuildMappingBlockers(TableSchema schema, MappingResolutionReport report)
    {
        var blockers = new List<MappingBlockerView>();
        for (var i = 0; i < schema.Columns.Count; i++)
        {
            var resolution = report.Columns[i];
            if (resolution.Status == MappingResolutionStatus.Decided)
            {
                continue;
            }

            var code = resolution.Candidate?.ConfirmationReason ?? resolution.SuggestionCode;
            blockers.Add(new MappingBlockerView
            {
                ColumnName = schema.Columns[i].Name,
                Status = MappingStatusText(resolution.Status),
                BlockerCode = resolution.BlockerCode,
                SuggestionCode = resolution.SuggestionCode,
                ReasonCode = code,
                CandidateTargetType = resolution.Candidate?.TargetType
            });
        }

        return blockers;
    }

    // ---------------------------------------------------------------- SQLite impact summary

    private static async Task<MappingImpactSummary?> MappingImpactSafeAsync(IStateStore state,
        LetheWakeConfig cfg, TableSyncConfig table, IReadOnlyList<MappingOverride> currentOverrides,
        IReadOnlyList<MappingOverride> projectedOverrides, CancellationToken ct)
    {
        try
        {
            return await MappingImpactAsync(state, cfg, table, currentOverrides, projectedOverrides, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Impact is advisory. A transient local-state failure must not hide the mapping columns.
            return null;
        }
    }

    private static async Task<MappingImpactSummary> MappingImpactAsync(IStateStore state, LetheWakeConfig cfg,
        TableSyncConfig table, IReadOnlyList<MappingOverride> currentOverrides,
        IReadOnlyList<MappingOverride> projectedOverrides, CancellationToken ct)
    {
        var currentPlan = TablePlan.Create(cfg, table with { MappingOverrides = currentOverrides.ToList() });
        var projectedPlan = TablePlan.Create(cfg, table with { MappingOverrides = projectedOverrides.ToList() });
        await state.InitializeAsync(ct);

        var hasWatermark = await state.GetWatermarkAsync(cfg.ProjectName, table.Name, ct) is not null;
        var openBatches = 0;
        var pending = 0;
        var recovery = state as IRecoveryStore;
        if (recovery is not null)
        {
            if (await recovery.GetCheckpointAsync(currentPlan.Identity, ct) is not null)
            {
                hasWatermark = true;
            }

            var checkpoints = await recovery.ListCheckpointsAsync(cfg.ProjectName, ct);
            if (checkpoints.Any(c =>
                    c.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(c.PipelineId) &&
                     c.PipelineId.Equals(currentPlan.PipelineId, StringComparison.Ordinal))))
            {
                hasWatermark = true;
            }
        }

        if (state is IRecoveryInventory inventory)
        {
            var work = await inventory.ListOpenWorkAsync(cfg.ProjectName, ct);
            foreach (var item in work)
            {
                var samePipeline = !string.IsNullOrWhiteSpace(item.PipelineId) &&
                    item.PipelineId.Equals(currentPlan.PipelineId, StringComparison.Ordinal);
                var sameTarget = string.Equals(item.TargetKey, currentPlan.TargetKey, StringComparison.Ordinal);
                var sameMapping = string.Equals(item.MappingHash, currentPlan.MappingHash, StringComparison.Ordinal);
                if (!samePipeline && !sameTarget && !sameMapping)
                {
                    continue;
                }

                if (string.Equals(item.Kind, "Batch", StringComparison.OrdinalIgnoreCase))
                {
                    openBatches++;
                }
                else
                {
                    pending++;
                }
            }
        }
        else if (recovery is not null)
        {
            openBatches = (await recovery.GetOpenBatchesAsync(currentPlan.Identity, ct)).Count;
            pending = (await recovery.GetPendingAsync(currentPlan.Identity, ct)).Count;
        }

        var willChange = !string.Equals(currentPlan.MappingHash, projectedPlan.MappingHash,
            StringComparison.Ordinal);
        return new MappingImpactSummary
        {
            HasExistingWatermark = hasWatermark,
            OpenBatchCount = openBatches,
            PendingOperationCount = pending,
            MappingHashWillChange = willChange,
            CurrentMappingHash = currentPlan.MappingHash,
            ProjectedMappingHash = projectedPlan.MappingHash,
            WarningCode = willChange
                ? "mapping_hash_will_change"
                : openBatches + pending > 0 ? "mapping_has_unfinished_work" : null
        };
    }
}
