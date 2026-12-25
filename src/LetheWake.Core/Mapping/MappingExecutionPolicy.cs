using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Mapping;

/// <summary>
/// The single W3 mapping truth source shared by preflight, CREATE TABLE DDL, row encoding,
/// simulated writes and target-readiness checks.
///
/// <see cref="ResolveForTable"/> always applies the table projection first and returns the full
/// inspectable report (including NeedsConfirmation / Blocked columns and every valid sibling
/// decision). <see cref="RequireDecisionsForTable"/> is the execution gate: it additionally runs
/// the schema-checking <see cref="MappingResolutionRules.RequireDdlDecisions(TableSchema, MappingResolutionReport)"/>
/// and <see cref="DdlTypeValidator.ValidateAndNormalize"/> and throws a machine-coded exception
/// instead of ever guessing DOUBLE, rounding, truncating or dropping an override.
/// </summary>
public static class MappingExecutionPolicy
{
    /// <summary>
    /// Builds the projected schema consumed by the mapping resolver, DDL writer and encoder.
    /// The original column metadata (including the null != 0 precision/scale distinction and column
    /// order) is carried verbatim. The original schema fingerprint is retained so a report produced
    /// from this projection validates against it through the existing schema gate.
    /// </summary>
    public static TableSchema ProjectSchema(TableSchema schema, TableSyncConfig table)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);
        var projection = SchemaFingerprint.Project(schema, table);
        return schema with { Columns = projection };
    }

    /// <summary>
    /// Resolves the projected table with the supplied (default: numeric) decision resolver.
    /// An empty override list passes null, preserving the original default policy byte-for-byte;
    /// a non-empty list is passed unchanged so unknown columns, invalid candidates and unconfirmed
    /// or blocked decisions can never be silently discarded. Every Decided column is checked with
    /// the shared DDL gates and normalized to the canonical target-type spelling; non-decided
    /// columns remain visible with their original NeedsConfirmation / Blocked state.
    /// </summary>
    public static MappingResolutionReport ResolveForTable(
        TableSchema schema,
        TableSyncConfig table,
        IMappingDecisionResolver? resolver = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);
        ct.ThrowIfCancellationRequested();

        var projected = ProjectSchema(schema, table);
        IReadOnlyList<MappingOverride>? overrides = table.MappingOverrides is { Count: > 0 } list ? list : null;
        var resolved = (resolver ?? NumericMappingDecisionResolver.Default).Resolve(projected, overrides, ct);
        if (resolved is null)
        {
            throw Failure(MappingResolutionCodes.InvalidDecision, projected.Columns[0].Name,
                "resolver returned a null report");
        }

        return ValidateAndNormalizeReport(projected, resolved);
    }

    /// <summary>
    /// The strict execution gate used before DDL generation or any row is encoded. All columns
    /// must be explicitly Decided, aligned with the projected original schema and accepted by
    /// <see cref="DdlTypeValidator.ValidateAndNormalize"/>; otherwise this throws and returns no
    /// decisions. The returned list is in projected source-column order with canonical target types.
    /// </summary>
    public static IReadOnlyList<MappingDecision> RequireDecisionsForTable(
        TableSchema schema,
        TableSyncConfig table,
        IMappingDecisionResolver? resolver = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);
        ct.ThrowIfCancellationRequested();

        var projected = ProjectSchema(schema, table);
        var report = ResolveForTable(schema, table, resolver, ct);
        var decisions = MappingResolutionRules.RequireDdlDecisions(projected, report);
        return DdlTypeValidator.ValidateAndNormalize(projected, decisions);
    }

    private static MappingResolutionReport ValidateAndNormalizeReport(
        TableSchema projected, MappingResolutionReport report)
    {
        if (report.FormatVersion != 1)
        {
            throw Failure(MappingResolutionCodes.InvalidDecision, projected.Columns[0].Name,
                $"report FormatVersion {report.FormatVersion} is not supported; expected 1");
        }

        if (!string.IsNullOrWhiteSpace(projected.Fingerprint) &&
            !string.IsNullOrWhiteSpace(report.SchemaFingerprint) &&
            !string.Equals(projected.Fingerprint, report.SchemaFingerprint, StringComparison.Ordinal))
        {
            throw Failure(MappingResolutionCodes.SchemaMismatch, projected.Columns[0].Name,
                "report SchemaFingerprint does not match the projected source schema");
        }

        if (report.Columns is null || report.Columns.Count != projected.Columns.Count)
        {
            throw Failure(MappingResolutionCodes.SchemaMismatch, projected.Columns[0].Name,
                $"column count mismatch: report has {report.Columns?.Count ?? 0}, projected schema has {projected.Columns.Count}");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var columns = new List<MappingResolution>(report.Columns.Count);
        for (var i = 0; i < projected.Columns.Count; i++)
        {
            var expectedColumn = projected.Columns[i];
            var resolution = report.Columns[i];
            if (resolution is null || resolution.Column is null || !Equals(resolution.Column, expectedColumn))
            {
                throw Failure(MappingResolutionCodes.SchemaMismatch, expectedColumn.Name,
                    $"report column at index {i} does not equal projected column '{expectedColumn.Name}'");
            }

            if (!seen.Add(resolution.Column.Name))
            {
                throw Failure(MappingResolutionCodes.DuplicateColumn, resolution.Column.Name,
                    "duplicate report column name");
            }

            if (resolution.FormatVersion != 1)
            {
                throw Failure(MappingResolutionCodes.InvalidDecision, expectedColumn.Name,
                    $"resolution FormatVersion {resolution.FormatVersion} is not supported; expected 1");
            }

            switch (resolution.Status)
            {
                case MappingResolutionStatus.Decided:
                {
                    // Validate every decided column with the exact same two gates DDL uses. A
                    // one-column schema keeps valid siblings visible even when another column is
                    // still waiting for confirmation.
                    var oneSchema = new TableSchema(projected.SchemaName, projected.TableName,
                        [expectedColumn], projected.Fingerprint);
                    var oneReport = report with { Columns = [resolution] };
                    var decisions = MappingResolutionRules.RequireDdlDecisions(oneSchema, oneReport);
                    var normalized = DdlTypeValidator.ValidateAndNormalize(oneSchema, decisions);
                    columns.Add(resolution with { Decision = normalized[0] });
                    break;
                }

                case MappingResolutionStatus.NeedsConfirmation:
                    if (resolution.Decision is not null || resolution.Candidate is null)
                    {
                        throw Failure(MappingResolutionCodes.InvalidDecision, expectedColumn.Name,
                            "NeedsConfirmation requires a Candidate and no MappingDecision");
                    }

                    columns.Add(resolution);
                    break;

                case MappingResolutionStatus.Blocked:
                    if (resolution.Decision is not null || resolution.Candidate is not null ||
                        string.IsNullOrWhiteSpace(resolution.BlockerCode))
                    {
                        throw Failure(MappingResolutionCodes.InvalidDecision, expectedColumn.Name,
                            "Blocked requires a non-blank BlockerCode and no Decision or Candidate");
                    }

                    columns.Add(resolution);
                    break;

                default:
                    throw Failure(MappingResolutionCodes.NotDecided, expectedColumn.Name,
                        $"status is {resolution.Status}; expected Decided, NeedsConfirmation or Blocked");
            }
        }

        var normalizedReport = report with { Columns = columns };
        if (columns.All(column => column.Status == MappingResolutionStatus.Decided))
        {
            // End-to-end proof: the whole report is aligned, Decided and canonical.
            var decisions = MappingResolutionRules.RequireDdlDecisions(projected, normalizedReport);
            var normalized = DdlTypeValidator.ValidateAndNormalize(projected, decisions);
            normalizedReport = normalizedReport with
            {
                Columns = normalizedReport.Columns
                    .Select((column, index) => column with { Decision = normalized[index] })
                    .ToArray()
            };
        }

        return normalizedReport;
    }

    private static InvalidOperationException Failure(string code, string? columnName, string detail)
    {
        var column = string.IsNullOrWhiteSpace(columnName) ? string.Empty : $" column '{columnName}':";
        return new InvalidOperationException($"{MappingResolutionCodes.NotDecided}: {code}:{column} {detail}");
    }
}
