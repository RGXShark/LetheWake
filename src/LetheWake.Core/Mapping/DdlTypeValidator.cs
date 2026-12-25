using LetheWake.Contracts;

namespace LetheWake.Core.Mapping;

/// <summary>Machine-readable codes reported by the final DDL target-type boundary.</summary>
public static class DdlTypeValidationCodes
{
    /// <summary>The target type text is not in the restricted Doris type whitelist.</summary>
    public const string InvalidTargetType = NumericMappingCodes.InvalidTargetType;

    /// <summary>A lossy target requires RuleSource Confirmed plus a non-blank ConfirmationReason.</summary>
    public const string ConfirmationRequired = MappingResolutionCodes.ConfirmationRequired;

    /// <summary>TargetType differs from the proven lossless default while the decision declares IsLossy=false.</summary>
    public const string SourceSemanticConflict = "mapping_ddl_source_semantic_conflict";

    /// <summary>The optional TargetCanonicalType contradicts the parsed TargetType.</summary>
    public const string TargetCanonicalMismatch = "mapping_ddl_target_canonical_mismatch";

    /// <summary>The decision list does not align with the original schema columns.</summary>
    public const string DecisionAlignment = "mapping_ddl_decision_alignment";
}

/// <summary>
/// Last gate before CREATE TABLE text is emitted. The W0 double-argument gate
/// (<see cref="MappingResolutionRules.RequireDdlDecisions(TableSchema, MappingResolutionReport)"/>)
/// proves that the report is structurally complete and belongs to the original schema; this
/// validator additionally proves that every decided TargetType:
/// * parses against the closed <see cref="DorisTargetTypes"/> whitelist and is emitted only in
///   its canonical normalized spelling (never the raw report text);
/// * does not silently change the source semantics: a target whose key differs from the
///   unconfirmed lossless baseline of the same policy must be an explicitly Confirmed decision
///   with a non-blank ConfirmationReason and IsLossy=true;
/// * agrees with the optional TargetCanonicalType carried alongside it.
/// A failure throws before any DDL text escapes the writer and names the offending column and a
/// machine-readable code. Row values are never accepted here and are never placed in an error.
/// </summary>
public static class DdlTypeValidator
{
    /// <summary>
    /// Validates every decision in schema order and returns decisions whose TargetType has been
    /// replaced by the canonical <see cref="DorisTargetTypes"/> spelling. Callers must emit only
    /// the returned TargetType text. All columns are validated before the caller can build a
    /// single line of executable DDL.
    /// </summary>
    public static IReadOnlyList<MappingDecision> ValidateAndNormalize(TableSchema schema,
        IReadOnlyList<MappingDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(decisions);

        var schemaColumns = schema.Columns;
        if (schemaColumns is null || schemaColumns.Count == 0)
        {
            throw Failure(DdlTypeValidationCodes.DecisionAlignment, null, "schema must contain at least one column");
        }

        if (decisions.Count != schemaColumns.Count)
        {
            throw Failure(DdlTypeValidationCodes.DecisionAlignment, null,
                $"decision count {decisions.Count} does not match schema column count {schemaColumns.Count}");
        }

        var normalized = new MappingDecision[decisions.Count];
        for (var i = 0; i < decisions.Count; i++)
        {
            var column = schemaColumns[i];
            var decision = decisions[i];
            if (column is null)
            {
                throw Failure(DdlTypeValidationCodes.DecisionAlignment, null, $"schema column at index {i} is null");
            }

            if (decision is null)
            {
                throw Failure(DdlTypeValidationCodes.DecisionAlignment, column.Name,
                    $"decision at index {i} is null");
            }

            if (!string.Equals(decision.SourceColumn, column.Name, StringComparison.Ordinal))
            {
                throw Failure(DdlTypeValidationCodes.DecisionAlignment, column.Name,
                    $"decision at index {i} is for column '{decision.SourceColumn}'");
            }

            if (!string.Equals(decision.NativeType, column.NativeType, StringComparison.Ordinal) ||
                decision.Precision != column.Precision || decision.Scale != column.Scale)
            {
                throw Failure(DdlTypeValidationCodes.DecisionAlignment, column.Name,
                    "decision source metadata does not match the original schema column");
            }

            if (!DorisTargetTypes.TryParse(decision.TargetType, out var target))
            {
                throw Failure(DdlTypeValidationCodes.InvalidTargetType, column.Name,
                    "TargetType is not in the restricted Doris DDL target-type whitelist");
            }

            var hasReason = !string.IsNullOrWhiteSpace(decision.ConfirmationReason);
            if (decision.ConfirmationReason is not null && !hasReason)
            {
                throw Failure(MappingResolutionCodes.InvalidDecision, column.Name,
                    "ConfirmationReason must not be blank when provided");
            }

            if (decision.RuleSource == MappingRuleSource.Confirmed && !hasReason)
            {
                throw Failure(DdlTypeValidationCodes.ConfirmationRequired, column.Name,
                    "a Confirmed decision requires a non-blank ConfirmationReason");
            }

            if (decision.RuleSource != MappingRuleSource.Confirmed && decision.ConfirmationReason is not null)
            {
                throw Failure(MappingResolutionCodes.InvalidDecision, column.Name,
                    "ConfirmationReason is set but RuleSource is not Confirmed");
            }

            if (!Enum.IsDefined(decision.RuleSource) || decision.RuleSource == MappingRuleSource.Unspecified)
            {
                throw Failure(MappingResolutionCodes.InvalidDecision, column.Name,
                    $"RuleSource {(int)decision.RuleSource} is not a usable mapping rule source");
            }

            if (decision.IsLossy && (decision.RuleSource != MappingRuleSource.Confirmed || !hasReason))
            {
                throw Failure(DdlTypeValidationCodes.ConfirmationRequired, column.Name,
                    "a lossy MappingDecision requires RuleSource Confirmed with a non-blank ConfirmationReason");
            }

            // Re-derive the proven lossless default for this source column with the same policy
            // that produced the report. Any different target is lossy by definition and may only
            // be emitted after explicit operator confirmation.
            var lossless = NumericMappingDecisionResolver.LosslessDefaultTarget(column);
            var lossy = lossless is null ||
                        !string.Equals(DorisTargetTypes.Key(lossless), target.Key, StringComparison.Ordinal);
            if (lossy)
            {
                if (decision.RuleSource != MappingRuleSource.Confirmed || !hasReason)
                {
                    throw Failure(DdlTypeValidationCodes.ConfirmationRequired, column.Name,
                        $"target type '{target.Text}' is not the proven lossless mapping for the source column and requires an explicitly Confirmed decision with a non-blank ConfirmationReason");
                }

                if (!decision.IsLossy)
                {
                    throw Failure(DdlTypeValidationCodes.SourceSemanticConflict, column.Name,
                        $"TargetType '{target.Text}' differs from the proven lossless mapping but the decision declares IsLossy=false");
                }
            }

            if (decision.TargetCanonicalType is { } canonical && canonical != target.TargetCanonical)
            {
                throw Failure(DdlTypeValidationCodes.TargetCanonicalMismatch, column.Name,
                    $"TargetCanonicalType {canonical} contradicts TargetType '{target.Text}'");
            }

            normalized[i] = decision with { TargetType = target.Text };
        }

        return normalized;
    }

    private static InvalidOperationException Failure(string code, string? columnName, string detail)
    {
        var column = string.IsNullOrWhiteSpace(columnName) ? string.Empty : $" column '{columnName}':";
        return new InvalidOperationException($"{code}:{column} {detail}");
    }
}
