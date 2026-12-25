using System.Reflection;
using LetheWake.Contracts;

namespace LetheWake.Core.Mapping;

public enum DorisTargetDiagnosticKind
{
    None = 0,
    TableMissing = 1,
    StructureIncompatible = 2,
    PermissionInsufficient = 3,
    Unclassified = 4
}

/// <summary>One machine-readable target readiness / DDL error diagnosis.</summary>
public sealed record DorisTargetDiagnostic(DorisTargetDiagnosticKind Kind, string Code, string Detail)
{
    public bool IsBlocking => Kind != DorisTargetDiagnosticKind.None;
}

/// <summary>A target column reported by Doris (name + type text from SHOW/DESCRIBE).</summary>
public sealed record DorisTargetColumn(string Name, string Type);

/// <summary>
/// Separates the three target-side failure classes that must never be conflated:
/// a missing table (a DDL can be suggested/confirmed), an incompatible existing structure
/// (do not silently fix), and insufficient permission (the operator must grant access).
/// It only classifies — it never executes DDL or changes a target.
/// </summary>
public static class DorisTargetDiagnostics
{
    public const string TableMissingCode = "target_table_missing";
    public const string StructureIncompatibleCode = "target_structure_incompatible";
    public const string PermissionInsufficientCode = "target_permission_insufficient";
    public const string UnclassifiedCode = "target_error_unclassified";

    private static readonly string[] s_permissionMarkers =
    [
        "access denied", "command denied", "permission denied", "not authorized", "unauthorized",
        "insufficient privilege", "no privilege", "requires privilege", "need (at least one of) the",
        "not have privilege", "not allowed to"
    ];

    private static readonly string[] s_missingMarkers =
    [
        "doesn't exist", "does not exist", "unknown table", "table not found", "no such table",
        "unknown database", "database does not exist"
    ];

    private static readonly string[] s_structureMarkers =
    [
        "unknown column", "duplicate column", "invalid column", "type mismatch", "incompatible",
        "column count", "cannot be converted", "data type mismatch", "schema mismatch",
        "unknown key", "conflicting column", "duplicate key name"
    ];

    public static DorisTargetDiagnostic Classify(int? errorNumber, string? message)
    {
        var detail = message ?? string.Empty;
        var lower = detail.ToLowerInvariant();

        if (errorNumber is 1044 or 1045 or 1142 or 1227 or 1370 || ContainsAny(lower, s_permissionMarkers))
        {
            return new DorisTargetDiagnostic(DorisTargetDiagnosticKind.PermissionInsufficient,
                PermissionInsufficientCode, detail);
        }

        if (errorNumber is 1146 or 1049 or 1109 or 1051 || ContainsAny(lower, s_missingMarkers))
        {
            return new DorisTargetDiagnostic(DorisTargetDiagnosticKind.TableMissing, TableMissingCode, detail);
        }

        if (errorNumber is 1050 or 1054 or 1060 or 1061 or 1364 || ContainsAny(lower, s_structureMarkers))
        {
            return new DorisTargetDiagnostic(DorisTargetDiagnosticKind.StructureIncompatible,
                StructureIncompatibleCode, detail);
        }

        return new DorisTargetDiagnostic(DorisTargetDiagnosticKind.Unclassified, UnclassifiedCode, detail);
    }

    /// <summary>Classifies an exception chain without referencing any database driver assembly.</summary>
    public static DorisTargetDiagnostic Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }

                continue;
            }

            var diagnostic = Classify(ReadErrorNumber(current), current.Message);
            if (diagnostic.Kind != DorisTargetDiagnosticKind.Unclassified)
            {
                return diagnostic;
            }

            if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return new DorisTargetDiagnostic(DorisTargetDiagnosticKind.Unclassified, UnclassifiedCode, exception.Message);
    }

    /// <summary>
    /// Compares the decided mapping target types with the columns actually reported by Doris.
    /// A missing expected column, or a column whose base type/precision/scale differs, is
    /// StructureIncompatible. Extra target-only columns are reported as incompatible too: the
    /// operator must review the existing table instead of letting an automatic repair guess.
    /// </summary>
    public static DorisTargetDiagnostic? CompareStructure(IReadOnlyList<MappingDecision> decisions,
        IReadOnlyList<DorisTargetColumn> targetColumns)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(targetColumns);

        var actualByName = new Dictionary<string, DorisTargetColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in targetColumns)
        {
            actualByName[column.Name] = column;
        }

        foreach (var decision in decisions)
        {
            if (!actualByName.TryGetValue(decision.SourceColumn, out var actual))
            {
                return Incompatible($"missing column '{decision.SourceColumn}'");
            }

            var expectedType = ParseComparableType(decision.TargetType);
            var actualType = ParseComparableType(actual.Type);
            if (!string.Equals(expectedType, actualType, StringComparison.Ordinal))
            {
                return Incompatible(
                    $"column '{decision.SourceColumn}' type '{actual.Type}' does not match expected '{decision.TargetType}'");
            }
        }

        foreach (var actual in targetColumns)
        {
            if (!decisions.Any(d => string.Equals(d.SourceColumn, actual.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Incompatible($"unexpected column '{actual.Name}' in target table");
            }
        }

        return null;
    }

    /// <summary>True when the error text or number denotes the three distinct classes.</summary>
    public static bool TryClassify(int? errorNumber, string? message, out DorisTargetDiagnostic diagnostic)
    {
        diagnostic = Classify(errorNumber, message);
        return diagnostic.Kind is DorisTargetDiagnosticKind.TableMissing
            or DorisTargetDiagnosticKind.StructureIncompatible
            or DorisTargetDiagnosticKind.PermissionInsufficient;
    }

    private static DorisTargetDiagnostic Incompatible(string detail) =>
        new(DorisTargetDiagnosticKind.StructureIncompatible, StructureIncompatibleCode, detail);

    private static bool ContainsAny(string text, string[] markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.Ordinal));

    private static int? ReadErrorNumber(Exception exception)
    {
        foreach (var name in new[] { "Number", "ErrorCode" })
        {
            var property = exception.GetType().GetProperty(name,
                BindingFlags.Public | BindingFlags.Instance);
            if (property is null || property.PropertyType != typeof(int) ||
                property.GetIndexParameters().Length != 0)
            {
                continue;
            }

            try
            {
                return (int)property.GetValue(exception)!;
            }
            catch (TargetInvocationException)
            {
                // Driver-specific property failed: fall back to message classification.
            }
        }

        return null;
    }

    private static string ParseComparableType(string? typeText)
    {
        if (string.IsNullOrWhiteSpace(typeText))
        {
            return string.Empty;
        }

        var normalized = typeText.Trim().ToUpperInvariant();
        normalized = normalized.Replace("DECIMALV3", "DECIMAL", StringComparison.Ordinal)
            .Replace("DATETIMEV2", "DATETIME", StringComparison.Ordinal);

        if (DorisTargetTypes.TryParse(normalized, out var parsed))
        {
            return parsed.Key;
        }

        return string.Concat(normalized.Where(c => !char.IsWhiteSpace(c)));
    }
}