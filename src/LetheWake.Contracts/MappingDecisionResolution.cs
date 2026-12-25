namespace LetheWake.Contracts;

/// <summary>Resolution state of one source column before any DDL is generated. Append-only values.</summary>
public enum MappingResolutionStatus
{
    /// <summary>A complete, validated MappingDecision is attached and may be used by DDL/encoder/fingerprint.</summary>
    Decided = 0,
    /// <summary>A candidate exists but needs explicit operator confirmation; no MappingDecision exists yet, so it must not reach DDL.</summary>
    NeedsConfirmation = 1,
    /// <summary>No usable mapping exists; the caller must stop and report BlockerCode (all columns are still returned).</summary>
    Blocked = 2
}

/// <summary>An unconfirmed proposal for a column. Advisory only; never a MappingDecision and never valid for DDL.</summary>
public sealed record MappingCandidate
{
    /// <summary>The proposed target type text (display only; not approved for DDL).</summary>
    public required string TargetType { get; init; }
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public MappingRuleSource RuleSource { get; init; }
    public required bool IsLossy { get; init; }
    public string? ConfirmationReason { get; init; }
    public string? Fingerprint { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Per-column result of the E→F numeric-decision boundary. The source metadata (ColumnSchema) is carried
/// verbatim; E supplies it and F resolves it. A column is usable by DDL only when Status is explicitly
/// Decided and Decision is non-null: the required MappingDecision.TargetType is never fabricated for an
/// undecided column. A NeedsConfirmation column has Candidate (a suggestion) and no Decision; a Blocked
/// column has a BlockerCode. Every other status, including a missing (null) status, is automatically
/// blocking. Null is deliberately distinct from Decided = 0.
/// </summary>
public sealed record MappingResolution
{
    /// <summary>The source column exactly as E's DescribeTableAsync returned it (NativeType/Precision/Scale preserved, null != 0).</summary>
    public required ColumnSchema Column { get; init; }
    /// <summary>
    /// The resolution state. Null means the producer supplied no state (for example a JSON payload without
    /// "status"); it is distinct from Decided = 0 and the DDL gate rejects it.
    /// </summary>
    public MappingResolutionStatus? Status { get; init; }
    /// <summary>Complete decision, non-null only when Status == Decided.</summary>
    public MappingDecision? Decision { get; init; }
    /// <summary>Unconfirmed candidate, non-null only when Status == NeedsConfirmation.</summary>
    public MappingCandidate? Candidate { get; init; }
    /// <summary>Blocking machine code, non-null when Status == Blocked (or an unknown status is treated as blocked).</summary>
    public string? BlockerCode { get; init; }
    /// <summary>Non-blocking advisory code (e.g. a recommended alternative). A suggestion never permits DDL use.</summary>
    public string? SuggestionCode { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Result for a whole table. Columns has exactly one entry per input ColumnSchema, in the same order, even
/// when several columns are blocked (a failure must list all columns, never stop at the first one). The
/// report never merges columns or drops failures. Downstream code must gate DDL through
/// <see cref="MappingResolutionRules.RequireDdlDecisions(MappingResolutionReport?)"/>.
/// </summary>
public sealed record MappingResolutionReport
{
    public required IReadOnlyList<MappingResolution> Columns { get; init; }
    public int FormatVersion { get; init; } = 1;
    /// <summary>Optional fingerprint of the original TableSchema; checked only when both sides provide a non-blank value.</summary>
    public string? SchemaFingerprint { get; init; }
}

/// <summary>Machine-readable codes used by <see cref="MappingResolution"/> and the DDL gate.</summary>
public static class MappingResolutionCodes
{
    public const string UnsupportedNativeType = "mapping_unsupported_native_type";
    public const string ConfirmationRequired = "mapping_confirmation_required";
    public const string NotDecided = "mapping_not_decided";
    public const string InvalidCandidate = "mapping_invalid_candidate";
    public const string SchemaMismatch = "mapping_schema_mismatch";
    public const string DuplicateColumn = "mapping_duplicate_column";
    public const string InvalidDecision = "mapping_invalid_decision";
    public const string UnknownOverrideColumn = "mapping_unknown_override_column";
}

/// <summary>Operator-supplied explicit column mapping input. Only F/mapping code may parse it into a resolution.</summary>
public sealed record MappingOverride
{
    public required string SourceColumn { get; init; }
    /// <summary>Explicit target type text; null means the override only fixes precision/scale.</summary>
    public string? TargetType { get; init; }
    /// <summary>
    /// Optional target-override precision. This is a target override parameter only; it must never
    /// overwrite source metadata (<see cref="ColumnSchema.Precision"/> or
    /// <see cref="MappingDecision.Precision"/>), which always remains the raw E-side value.
    /// </summary>
    public int? Precision { get; init; }
    /// <summary>
    /// Optional target-override scale. This is a target override parameter only; it must never
    /// overwrite source metadata (<see cref="ColumnSchema.Scale"/> or
    /// <see cref="MappingDecision.Scale"/>), which always remains the raw E-side value.
    /// </summary>
    public int? Scale { get; init; }
    /// <summary>Only an explicitly confirmed override may become a Decided MappingDecision.</summary>
    public bool Confirmed { get; init; }
    public string? Reason { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Optional E→F boundary (pure, synchronous, not a plugin API; plugin authors need not implement it).
/// E supplies raw native metadata through the existing TableSchema/ColumnSchema produced by
/// ISourceAdapter.DescribeTableAsync. The F-owned implementation (or a W1 test double) interprets
/// explicit MappingOverride entries and returns a mapping decision for EVERY column.
/// </summary>
public interface IMappingDecisionResolver
{
    /// <summary>
    /// Resolve every column of <paramref name="schema"/>. Must never drop a column: report.Columns.Count ==
    /// schema.Columns.Count with identical order and Column name. A column whose decision is not yet safe
    /// is NeedsConfirmation (Candidate present, Decision null) or Blocked (BlockerCode); no MappingDecision
    /// with a placeholder TargetType may be produced for it.
    /// </summary>
    MappingResolutionReport Resolve(TableSchema schema, IReadOnlyList<MappingOverride>? overrides, CancellationToken ct);
}

/// <summary>
/// Downstream DDL gate: only fully Decided columns whose decisions are complete and belong to the
/// resolved column may be turned into MappingDecision values. The single-argument overloads validate
/// the report alone; the TableSchema overloads additionally prove that the report still covers the
/// original E-side schema in the same order and with identical native metadata.
/// </summary>
public static class MappingResolutionRules
{
    /// <summary>True only when the report is internally complete and every column is explicitly Decided.</summary>
    public static bool IsDdlReady(MappingResolutionReport? report) =>
        Validate(report, null, verifyOriginalSchema: false, out _) is null;

    /// <summary>True only when the report is internally complete, explicitly Decided and identical to the original schema column set.</summary>
    public static bool IsDdlReady(TableSchema? originalSchema, MappingResolutionReport? report) =>
        Validate(report, originalSchema, verifyOriginalSchema: true, out _) is null;

    /// <summary>
    /// Returns the DDL-usable decisions in source order, or throws InvalidOperationException whose
    /// message starts with <see cref="MappingResolutionCodes.NotDecided"/> and names the concrete
    /// reason code and offending column. Callers must use this (or the schema overload) before
    /// emitting DDL; a Candidate is never returned.
    /// </summary>
    public static IReadOnlyList<MappingDecision> RequireDdlDecisions(MappingResolutionReport? report) =>
        Require(report, null, verifyOriginalSchema: false);

    /// <summary>Schema-checking counterpart of <see cref="RequireDdlDecisions(MappingResolutionReport?)"/>.</summary>
    public static IReadOnlyList<MappingDecision> RequireDdlDecisions(TableSchema? originalSchema, MappingResolutionReport? report) =>
        Require(report, originalSchema, verifyOriginalSchema: true);

    private static IReadOnlyList<MappingDecision> Require(
        MappingResolutionReport? report,
        TableSchema? originalSchema,
        bool verifyOriginalSchema)
    {
        var failure = Validate(report, originalSchema, verifyOriginalSchema, out var decisions);
        if (failure is not null)
        {
            throw new InvalidOperationException(failure);
        }

        return decisions;
    }

    private static string? Validate(
        MappingResolutionReport? report,
        TableSchema? originalSchema,
        bool verifyOriginalSchema,
        out IReadOnlyList<MappingDecision> decisions)
    {
        decisions = [];
        if (report is null)
        {
            return Failure(MappingResolutionCodes.InvalidDecision, null, "report is null");
        }

        if (report.FormatVersion != 1)
        {
            return Failure(MappingResolutionCodes.InvalidDecision, FirstColumnName(report),
                $"report FormatVersion {report.FormatVersion} is not supported; expected 1");
        }

        if (report.Columns is not { Count: > 0 })
        {
            return Failure(MappingResolutionCodes.InvalidDecision, null, "report has no columns");
        }

        var seenReportNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < report.Columns.Count; i++)
        {
            var name = report.Columns[i]?.Column?.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (!seenReportNames.Add(name))
            {
                return Failure(MappingResolutionCodes.DuplicateColumn, name, $"duplicate report column name at index {i}");
            }
        }

        if (verifyOriginalSchema)
        {
            var schemaFailure = ValidateOriginalSchema(originalSchema, report);
            if (schemaFailure is not null)
            {
                return schemaFailure;
            }
        }

        var validated = new MappingDecision[report.Columns.Count];
        for (var i = 0; i < report.Columns.Count; i++)
        {
            var resolution = report.Columns[i];
            if (resolution is null)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, null, $"report column at index {i} is null");
            }

            var column = resolution.Column;
            var columnName = column?.Name;
            if (resolution.FormatVersion != 1)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"resolution FormatVersion {resolution.FormatVersion} is not supported; expected 1");
            }

            if (column is null)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, null, $"report column at index {i} has no Column metadata");
            }

            if (string.IsNullOrWhiteSpace(columnName))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, null, $"report column at index {i} has a blank name");
            }

            if (string.IsNullOrWhiteSpace(column.NativeType))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName, "Column.NativeType is blank");
            }

            if (resolution.Status is not { } status)
            {
                return Failure(MappingResolutionCodes.NotDecided, columnName, "status is missing");
            }

            if (!Enum.IsDefined(status))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"status value {(int)status} is not a defined MappingResolutionStatus");
            }

            if (status != MappingResolutionStatus.Decided)
            {
                var detail = $"status is {status}; DDL requires Decided";
                if (!string.IsNullOrWhiteSpace(resolution.BlockerCode))
                {
                    detail += $"; BlockerCode is '{resolution.BlockerCode}'";
                }

                if (resolution.Candidate is null && string.IsNullOrWhiteSpace(resolution.BlockerCode))
                {
                    detail += "; neither Candidate nor BlockerCode is present";
                }

                return Failure(MappingResolutionCodes.NotDecided, columnName, detail);
            }

            var decision = resolution.Decision;
            if (decision is null)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName, "status Decided has no MappingDecision");
            }

            if (resolution.Candidate is not null)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    "status Decided must not carry a Candidate");
            }

            if (!string.IsNullOrWhiteSpace(resolution.BlockerCode))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"status Decided must not carry BlockerCode '{resolution.BlockerCode}'");
            }

            if (decision.FormatVersion != 1)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.FormatVersion {decision.FormatVersion} is not supported; expected 1");
            }

            if (!string.Equals(decision.SourceColumn, columnName, StringComparison.Ordinal))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.SourceColumn '{decision.SourceColumn}' does not match column '{columnName}'");
            }

            if (!string.Equals(decision.NativeType, column.NativeType, StringComparison.Ordinal))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.NativeType '{decision.NativeType}' does not match column NativeType '{column.NativeType}'");
            }

            if (decision.Precision != column.Precision)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.Precision ({FormatNullable(decision.Precision)}) does not match column Precision ({FormatNullable(column.Precision)})");
            }

            if (decision.Scale != column.Scale)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.Scale ({FormatNullable(decision.Scale)}) does not match column Scale ({FormatNullable(column.Scale)})");
            }

            if (string.IsNullOrWhiteSpace(decision.TargetType))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName, "Decision.TargetType is blank");
            }

            if (string.IsNullOrWhiteSpace(decision.Fingerprint))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName, "Decision.Fingerprint is blank");
            }

            if (!Enum.IsDefined(decision.RuleSource) || decision.RuleSource == MappingRuleSource.Unspecified)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.RuleSource {(int)decision.RuleSource} is not a usable mapping rule source");
            }

            if (decision.TargetCanonicalType is { } canonicalType && !Enum.IsDefined(canonicalType))
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    $"Decision.TargetCanonicalType {(int)canonicalType} is not defined");
            }

            var hasConfirmationReason = !string.IsNullOrWhiteSpace(decision.ConfirmationReason);
            if (decision.ConfirmationReason is not null && !hasConfirmationReason)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    "Decision.ConfirmationReason must not be blank when provided");
            }

            if (hasConfirmationReason && decision.RuleSource != MappingRuleSource.Confirmed)
            {
                return Failure(MappingResolutionCodes.InvalidDecision, columnName,
                    "Decision.ConfirmationReason is set but RuleSource is not Confirmed");
            }

            if (decision.RuleSource == MappingRuleSource.Confirmed && !hasConfirmationReason)
            {
                return Failure(MappingResolutionCodes.ConfirmationRequired, columnName,
                    "Decision.RuleSource is Confirmed but Decision.ConfirmationReason is missing");
            }

            if (decision.IsLossy && (decision.RuleSource != MappingRuleSource.Confirmed || !hasConfirmationReason))
            {
                return Failure(MappingResolutionCodes.ConfirmationRequired, columnName,
                    "Lossy mapping decision requires RuleSource Confirmed with a non-blank ConfirmationReason");
            }

            validated[i] = decision;
        }

        decisions = validated;
        return null;
    }

    private static string? ValidateOriginalSchema(TableSchema? originalSchema, MappingResolutionReport report)
    {
        if (originalSchema is null)
        {
            return Failure(MappingResolutionCodes.SchemaMismatch, null, "original TableSchema is null");
        }

        if (originalSchema.Columns is not { Count: > 0 })
        {
            return Failure(MappingResolutionCodes.SchemaMismatch, null, "original TableSchema has no columns");
        }

        var seenOriginalNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < originalSchema.Columns.Count; i++)
        {
            var column = originalSchema.Columns[i];
            if (column is null)
            {
                return Failure(MappingResolutionCodes.SchemaMismatch, null,
                    $"original schema column at index {i} is null");
            }

            if (string.IsNullOrWhiteSpace(column.Name))
            {
                return Failure(MappingResolutionCodes.SchemaMismatch, null,
                    $"original schema column at index {i} has a blank name");
            }

            if (!seenOriginalNames.Add(column.Name))
            {
                return Failure(MappingResolutionCodes.DuplicateColumn, column.Name,
                    $"original schema contains a duplicate column name at index {i}");
            }
        }

        var contextColumn = originalSchema.Columns[0].Name;
        if (!string.IsNullOrWhiteSpace(originalSchema.Fingerprint) &&
            !string.IsNullOrWhiteSpace(report.SchemaFingerprint) &&
            !string.Equals(originalSchema.Fingerprint, report.SchemaFingerprint, StringComparison.Ordinal))
        {
            return Failure(MappingResolutionCodes.SchemaMismatch, contextColumn,
                $"SchemaFingerprint mismatch: original '{originalSchema.Fingerprint}', report '{report.SchemaFingerprint}'");
        }

        if (report.Columns.Count != originalSchema.Columns.Count)
        {
            var originalNames = string.Join(", ", originalSchema.Columns.Select(column => column.Name));
            var reportedNames = string.Join(", ", report.Columns.Select(column => column?.Column?.Name ?? "<null>"));
            return Failure(MappingResolutionCodes.SchemaMismatch, contextColumn,
                $"column count mismatch: report has {report.Columns.Count}, original schema has {originalSchema.Columns.Count}; " +
                $"original columns [{originalNames}], report columns [{reportedNames}]");
        }

        for (var i = 0; i < originalSchema.Columns.Count; i++)
        {
            var expected = originalSchema.Columns[i];
            var resolution = report.Columns[i];
            if (resolution is null)
            {
                return Failure(MappingResolutionCodes.SchemaMismatch, expected.Name,
                    $"report column at index {i} is null; expected the original column '{expected.Name}'");
            }

            if (resolution.Column is null)
            {
                return Failure(MappingResolutionCodes.SchemaMismatch, expected.Name,
                    $"report column at index {i} has no Column metadata; expected the original column '{expected.Name}'");
            }

            if (!Equals(resolution.Column, expected))
            {
                return Failure(MappingResolutionCodes.SchemaMismatch, expected.Name,
                    $"report column at index {i} ('{resolution.Column.Name}') does not equal original schema column '{expected.Name}'");
            }
        }

        return null;
    }

    private static string? FirstColumnName(MappingResolutionReport report) =>
        report.Columns is { Count: > 0 } ? report.Columns[0]?.Column?.Name : null;

    private static string FormatNullable(int? value) => value?.ToString() ?? "null";

    private static string Failure(string code, string? columnName, string detail)
    {
        var qualifiedCode = string.Equals(code, MappingResolutionCodes.NotDecided, StringComparison.Ordinal)
            ? MappingResolutionCodes.NotDecided
            : MappingResolutionCodes.NotDecided + ": " + code;
        var column = string.IsNullOrWhiteSpace(columnName) ? string.Empty : " column '" + columnName + "':";
        return qualifiedCode + ":" + column + " " + detail;
    }
}
